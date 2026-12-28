using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The x86-16 back end's spilling (docs/X86-BACKEND.md): moving a value out of the register file and
/// into the frame when linear scan cannot place it - which on this target is usually not because six
/// registers ran out, but because a <c>CALL</c> destroys the whole caller-saved file and a value live
/// across it may not sit in any of them.
///
/// x86 is a memory-operand machine, so the cheapest spill needs no reload code: a spilled value
/// simply <b>is</b> its frame cell, and every legal instruction that touched the register names that
/// cell. Two kinds of cell exist, and the cheaper one is tried first:
///
/// - an incoming <b>parameter</b> is already in the frame where the caller pushed it, and an IR
///   argument is an SSA value nothing writes - so it costs literally nothing: the prologue copy is
///   dropped and the uses address <c>[BP+6]</c> directly;
/// - any other value gets a fresh stack slot, and its defining instruction writes there instead of
///   into a register.
///
/// Values that cannot become a memory operand are shortened instead: stable addresses are
/// rematerialized at each use, pointer parameters reload from their incoming cell, and an ordinary
/// value can be split through an explicit store/reload spill slot.
/// </summary>
internal static partial class Spiller {

  // where the emitter can take a memory operand: the Emit2 family accepts reg,mem / mem,reg / mem,imm
  private static readonly HashSet<MOpcode> _memoryCapable = [
    MOpcode.Mov, MOpcode.Add, MOpcode.Sub, MOpcode.And, MOpcode.Or, MOpcode.Xor,
    MOpcode.Adc, MOpcode.Sbb, MOpcode.Cmp,
  ];

  /// <summary>
  /// How far along the spiller is, as three counts that a move must lower to be worth applying. It is
  /// the measure the allocator's loop is proved to terminate on - see
  /// <c>LinearScanAllocator.AdvanceSpiller</c>, which states the argument each component carries.
  /// </summary>
  /// <param name="Untouched">
  /// virtual registers still present that the spiller has not moved yet. Every move consumes its
  /// subject - the id is replaced by fresh ones or a memory cell, or retained only on one side of a
  /// call and marked moved. Every id a move mints is recorded in <see cref="X86MachineFunction.MovedValues"/>
  /// at birth, so a first move on a value lowers this by one and nothing can ever raise it.
  /// </param>
  /// <param name="Crossings">
  /// live ranges caught across an instruction that clobbers physical registers - the pressure this
  /// target makes all by itself, since one <c>CALL</c> destroys the whole allocatable file. Splitting a
  /// range is what removes one, so a split of a value the spiller has already moved has to show that it
  /// removed one to be worth another cell.
  /// </param>
  /// <param name="Unsettled">
  /// uses whose recomputable operand is still defined outside their preparation run. Rematerializing
  /// settles every use of one value and, inserting at the FRONT of the run, unsettles none - so the
  /// one move that may legitimately be repeated on a value it has already touched lowers this.
  /// </param>
  /// <param name="Present">
  /// virtual registers present at all. Only a direct spill lowers it (it mints nothing and its subject
  /// becomes a frame cell), which is what a repeat spill has to show for itself.
  /// </param>
  internal readonly record struct Progress(int Untouched, int Crossings, int Unsettled, int Present) {

    public static Progress Of(X86MachineFunction function) {
      var census = ValueCensus.Of(function);
      var writtenArguments = WrittenArguments(function);
      var present = new HashSet<int>();
      var mentioned = new List<int>();
      var unsettled = 0;
      foreach (var block in function.Blocks)
        foreach (var instruction in block.Instructions) {
          ValueCensus.Mentioned(instruction, mentioned);
          present.UnionWith(mentioned);
          if (instruction.Operands is [MOperand.Register { Reg: { IsVirtual: true } target }, { } source]
              && IsRecomputable(instruction, source, writtenArguments)
              && census.DefinitionsOf(target.VirtualId) == 1
              && ReadsTheSameOperandsAtEveryUse(census, instruction, target.VirtualId))
            unsettled += UnsettledUses(census, instruction, target.VirtualId);
        }
      var clobbers = GetClobberIndices(function);
      var crossings = LivenessAnalysis.Compute(function)
        .Sum(interval => CrossingsOf(clobbers, interval));
      return new(present.Count(value => !function.MovedValues.Contains(value)), crossings, unsettled,
        present.Count);
    }

    /// <summary>Whether this state is strictly closer to an allocation than <paramref name="other"/>.</summary>
    public bool IsBelow(Progress other) => this.Untouched != other.Untouched ? this.Untouched < other.Untouched
      : this.Crossings != other.Crossings ? this.Crossings < other.Crossings
      : this.Unsettled != other.Unsettled ? this.Unsettled < other.Unsettled
      : this.Present < other.Present;
  }

  /// <summary>
  /// Shortens one value's live range by RECOMPUTING it at each use instead of keeping it in a
  /// register, and returns whether it moved anything.
  ///
  /// This is the answer for the case spilling cannot touch. A frame address - the <c>LEA</c> that puts
  /// an array's base where a GEP can index from it - is used as a memory BASE, and a base has to be in
  /// a register, so the spiller refuses it. If a call or an inline-asm block sits between the LEA and
  /// the use, the value is live across a clobber of the whole register file with nowhere to go, and
  /// the function selects but never routes.
  ///
  /// Recomputing is free of that problem because the LEA depends on nothing but BP: putting a fresh
  /// copy in front of each use makes every live range as short as the use's own operand setup, so no
  /// clobber can fall inside one. A definition already standing there is left alone because moving it
  /// again cannot shorten anything - <see cref="UnsettledUses"/> is what that means exactly, and the
  /// reason it is not simply "adjacent".
  ///
  /// <para>
  /// A <c>MOV reg, immediate</c> qualifies for the same reason and even more plainly - it depends on
  /// nothing whatever. It matters because the SCHEDULER runs first and is free to hoist every such
  /// move to the head of its block, all of them being ready at once: sixteen stores through a far
  /// pointer supply sixteen independent constant loads, and a block that needs at most two registers
  /// at a time then wants sixteen. Recomputing puts each back beside the one instruction that reads it.
  /// </para>
  /// </summary>
  internal static bool RematerializeOne(X86MachineFunction function, TargetCost? cost = null)
    => RematerializeSome(function, cost, 1) > 0;

  /// <summary>
  /// <see cref="RematerializeOne"/> up to <paramref name="limit"/> times from one census, answering how
  /// many values it recomputed (#997). A procedure with a constant beside each of a thousand calls needs
  /// a thousand of these, and a census and a walk of the whole procedure for each is what made the
  /// allocator's time grow with the square of the procedure.
  ///
  /// <para>
  /// The census stays true of everything recomputing a value leaves alone: a value's definitions, uses
  /// and positions change only in the blocks holding that value's definition and uses, and a copy of a
  /// definition that reads no virtual register mentions nothing that was there before. So after the
  /// first value, and only when that one read no virtual register, a further one is taken only when
  /// its definition reads no virtual register either and none of its blocks was touched yet - and then
  /// every test it passes here is the test it would pass against a fresh census. What is left over is
  /// offered in the next round.
  /// </para>
  /// </summary>
  internal static int RematerializeSome(X86MachineFunction function, TargetCost? cost, int limit) {
    ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
    if (TryReloadAddressArgument(function))
      return 1;

    var census = ValueCensus.Of(function);
    var touched = new HashSet<MBlock>(ReferenceEqualityComparer.Instance);
    var done = 0;
    LivenessAnalysis.Liveness? liveness = null;
    SpillVerdicts? verdicts = null;
    var writtenArguments = WrittenArguments(function);
    foreach (var block in function.Blocks)
      foreach (var instr in block.Instructions.ToList()) {
        if (instr.Operands is not [MOperand.Register { Reg: { IsVirtual: true } target }, { } source]
            || !IsRecomputable(instr, source, writtenArguments))
          continue;
        // after the first value only what the census still describes - see the summary
        if (done > 0 && (ReadsVirtual(source) || census.NamedIn(target.VirtualId, touched)))
          continue;
        if (census.DefinitionsOf(target.VirtualId) != 1 || census.UsesOf(target.VirtualId).Count == 0)
          continue;
        if (!ReadsTheSameOperandsAtEveryUse(census, instr, target.VirtualId))
          continue;                              // an operand is rewritten in between - see below
        if (UnsettledUses(census, instr, target.VirtualId) == 0)
          continue;                              // nothing to gain, and re-doing it would never settle
        if (cost is not null) {
          if (!IsProfitable(verdicts ??= SpillVerdicts.Of(function), census, instr, target, cost))
            continue;
          if (source is MOperand.Memory memory && HasVirtualInput(memory)
              && !HasLiveInputs(function, census, instr, target.VirtualId, memory,
                liveness ??= LivenessAnalysis.Analyze(function)))
            continue;
        }
        census.Touch(target.VirtualId, touched);
        Rematerialize(function, census, instr, target.VirtualId);
        // copies of a definition that reads a virtual register add uses of that register elsewhere
        if (++done == limit || ReadsVirtual(source))
          return done;
      }
    return done;
  }

  private static bool ReadsVirtual(MOperand source)
    => source is MOperand.Memory memory && (HasVirtualInput(memory) || memory.Segment is { IsVirtual: true });

  /// <summary>
  /// Whether a two-operand definition can simply be written again wherever its value is wanted: an
  /// address form, which recomputes from the frame, a constant, which depends on nothing at all, or a
  /// reload of a parameter cell nothing in the body writes.
  ///
  /// <para>
  /// The last is what <see cref="TryReloadAddressArgument"/> leaves behind: one <c>MOV v, [BP+n]</c>
  /// in front of each dereference of a pointer parameter. Each is settled where it stands, but a frame
  /// address formed FROM it is recomputable too, and recomputing that address in front of a later use
  /// copies the read of <c>v</c> along with it - stretching the reload's range from its own use to the
  /// new one. The reload is a value used as a memory base, so the spiller cannot move it to memory; if
  /// it could not be recomputed either, it was stuck. Under <c>$OPTIMIZE OFF</c> that is exactly what
  /// a generator's <c>MoveNext</c> produced: the scheduler lifted the field-address chain of an
  /// inlined adapter's state above its stores, rematerializing put each address back beside its store,
  /// and five pointer reloads were left live at once on a machine with three base registers. A cell
  /// the body never writes reads the same at every point of the call, so the copy is as good as the
  /// original - the same reason the reload itself was sound.
  /// </para>
  /// </summary>
  private static bool IsRecomputable(MInstr definition, MOperand source, IReadOnlySet<int> writtenArguments) {
    if (definition.Opcode == MOpcode.Mov && source is MOperand.ParamCell cell)
      return definition.Condition is null
        && definition.Effect is { ReadsFlags: false, WritesFlags: false, WritesMemory: false }
        && definition.Effect.WrittenRegs is [0]
        && !writtenArguments.Contains(cell.ArgumentIndex) && !writtenArguments.Contains(_anyArgument);
    return IsRecomputable(definition, source);
  }

  /// <summary>Stands for every parameter in <see cref="WrittenArguments"/>.</summary>
  private const int _anyArgument = -1;

  /// <summary>
  /// The parameters whose cell some instruction of the body may write: any instruction that writes
  /// memory and names one. A reload of such a cell depends on where it stands, so it is not
  /// recomputable. Inline assembly can address the frame without naming a cell, so its presence
  /// counts as writing all of them.
  /// </summary>
  private static HashSet<int> WrittenArguments(X86MachineFunction function) {
    var written = new HashSet<int>();
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Opcode == MOpcode.InlineAsm)
        written.Add(_anyArgument);
      else if (instruction.Effect.WritesMemory)
        foreach (var operand in instruction.Operands)
          if (operand is MOperand.ParamCell cell)
            written.Add(cell.ArgumentIndex);
    }
    return written;
  }


  /// <summary>An address form recomputed from the frame, or a constant that depends on nothing.</summary>
  private static bool IsRecomputable(MInstr definition, MOperand source) {
    if (definition.Condition is not null || definition.Effect is {
        ReadsFlags: true } or { WritesFlags: true } or { ReadsMemory: true } or { WritesMemory: true }
        || definition.Effect.WrittenRegs is not [0])
      return false;

    return definition.Opcode switch {
      // A paired address needs BX specifically, which may already hold a staged argument.
      MOpcode.Lea when source is MOperand.Memory { Base: not null, Index: not null } => false,
      MOpcode.Lea when source is MOperand.Memory memory => memory.Segment is null && memory.SegmentCell is null
        && IsStableAddressRegister(memory.Base) && IsStableAddressRegister(memory.Index),
      MOpcode.Lea => source is MOperand.StackSlot or MOperand.DataOffset,
      MOpcode.Mov => source is MOperand.Immediate or MOperand.DataOffset,
      _ => false,
    };
  }

  private static bool IsStableAddressRegister(MReg? register)
    => register is null or { IsVirtual: true } or { Physical: Asm.Reg.BP };

  private static bool HasVirtualInput(MOperand.Memory memory)
    => memory.Base is { IsVirtual: true } || memory.Index is { IsVirtual: true };

  /// <summary>Price the extra code, accounting for x86's ability to fold a spill into its users.</summary>
  private static bool IsProfitable(SpillVerdicts verdicts, ValueCensus census, MInstr definition,
      MReg target, TargetCost cost) {
    var width = StorageBytes(target.Size);
    var prefix = width == 4 ? 1 : 0;
    var recipeBytes = definition.Opcode == MOpcode.Mov ? 1 + width + prefix : 4 + prefix;
    var frameMoveBytes = 3 + prefix;             // opcode, ModRM and an assumed byte displacement
    var direct = verdicts.CanSpill(target.VirtualId, isArgument: false);
    var spillDefinitionBytes = direct ? frameMoveBytes + width : recipeBytes + frameMoveBytes;
    var spillUseBytes = direct ? 1 : frameMoveBytes;
    return cost.PreferRematerialization(census.UsesOf(target.VirtualId).Count, recipeBytes,
      spillDefinitionBytes, spillUseBytes);
  }

  /// <summary>Optional recipes must not make an otherwise dead input live again.</summary>
  private static bool HasLiveInputs(X86MachineFunction function, ValueCensus census, MInstr definition,
      int virtualId, MOperand.Memory memory, LivenessAnalysis.Liveness liveness) {
    if (census.PositionOf(definition) is not { } definedAt)
      return false;
    var inputs = new HashSet<int>();
    Name(inputs, memory.Base);
    Name(inputs, memory.Index);
    var blockStart = function.Blocks.TakeWhile(block => !ReferenceEquals(block, definedAt.Block))
      .Sum(block => block.Instructions.Count);
    foreach (var use in census.UsesOf(virtualId)) {
      if (census.PositionOf(use) is not { } usedAt || !ReferenceEquals(usedAt.Block, definedAt.Block))
        return false;
      var at = PreparationStart(census, usedAt.Block, usedAt.Index, virtualId);
      if (at <= definedAt.Index || !inputs.IsSubsetOf(liveness.LiveAfter[blockStart + at - 1]))
        return false;
    }
    return true;
  }

  /// <summary>
  /// Whether recomputing the definition in front of each of its uses would read the same operands it
  /// reads where it stands.
  ///
  /// <para>
  /// A frame slot, a data offset and an immediate depend on nothing the program can write, so they
  /// always would. <c>LEA d, [base+index]</c> does not: it reads two REGISTERS, and a copy placed
  /// where either has been written again computes a different address. <c>b(i) = i AND 255</c> is that
  /// shape - the counter is the element index AND the value the loop increments - and the scheduler
  /// puts the store below the increment, so the recomputed address was <c>b(i+1)</c>: the whole array
  /// shifted by one and one byte written past its end.
  /// </para>
  /// <para>
  /// The test is therefore the straight line each copy would be inserted into. Every use has to sit in
  /// the definition's own block, below it, with nothing in between writing an operand - and then no
  /// control flow can reach the copy without passing the definition, so the two read the same thing.
  /// A use anywhere else is refused rather than analysed: this runs inside the allocator's move loop
  /// and a dominance walk per candidate is not what that loop can afford.
  /// </para>
  /// </summary>
  private static bool ReadsTheSameOperandsAtEveryUse(ValueCensus census, MInstr definition, int virtualId) {
    var operands = new HashSet<int>();
    foreach (var operand in definition.Operands)
      if (operand is MOperand.Memory memory) {
        Name(operands, memory.Base);
        Name(operands, memory.Index);
        Name(operands, memory.Segment);
      }
    if (operands.Count == 0)
      return true;
    if (census.PositionOf(definition) is not { } definedAt)
      return false;
    foreach (var use in census.UsesOf(virtualId)) {
      if (census.PositionOf(use) is not { } usedAt
          || !ReferenceEquals(usedAt.Block, definedAt.Block) || usedAt.Index <= definedAt.Index)
        return false;
      if (PreparationStart(census, usedAt.Block, usedAt.Index, virtualId) <= definedAt.Index)
        return false;
      for (var at = definedAt.Index + 1; at < usedAt.Index; ++at)
        if (LivenessAnalysis.RegistersOf(definedAt.Block.Instructions[at]).Writes.Any(operands.Contains))
          return false;
    }
    return true;
  }

  private static void Name(HashSet<int> into, MReg? register) {
    if (register is { IsVirtual: true } value)
      into.Add(value.VirtualId);
  }

  /// <summary>
  /// Shortens a read-only pointer parameter to one tiny live range per dereference. The pointer's
  /// original value remains in the caller-owned parameter cell for the whole call, so each use can
  /// reload it immediately before the instruction that needs an address register. This is the
  /// address equivalent of spilling an ordinary parameter directly to <see cref="MOperand.ParamCell"/>;
  /// the extra move exists only because an x86-16 memory base itself cannot be memory.
  /// </summary>
  private static bool TryReloadAddressArgument(X86MachineFunction function) {
    var census = ValueCensus.Of(function);
    foreach (var load in function.ArgumentLoads.ToList()) {
      if (!IsAddressOnly(function, load.VirtualId))
        continue;

      foreach (var block in function.Blocks)
        for (var i = block.Instructions.Count - 1; i >= 0; --i) {
          var instruction = block.Instructions[i];
          if (!UsesAsAddress(instruction, load.VirtualId))
            continue;

          var fresh = MReg.Virtual(function.VirtualRegisterCount++, MRegSize.Word);
          function.MovedValues.Add(fresh.VirtualId);
          var operands = instruction.Operands.Select(operand => operand is MOperand.Memory memory
            ? memory with {
              Base = Replace(memory.Base, load.VirtualId, fresh),
              Index = Replace(memory.Index, load.VirtualId, fresh),
              Segment = Replace(memory.Segment, load.VirtualId, fresh),
            }
            : operand).ToArray();
          block.Instructions[i] = new MInstr(instruction.Opcode, operands, instruction.Effect,
            instruction.Condition, instruction.Clobbers);
          i = InsertPreparation(census, block, i, load.VirtualId, at => Reload(fresh,
            new MOperand.ParamCell(load.ArgumentIndex, load.ByteDelta, MRegSize.Word),
            WithPendingStaging(block, at, [])));
        }

      function.ArgumentLoads.Remove(load);
      return true;
    }
    return false;
  }

  /// <summary>True when every machine use is as an address base/index and nothing redefines it.</summary>
  private static bool IsAddressOnly(X86MachineFunction function, int virtualId) {
    var found = false;
    foreach (var instruction in function.AllInstructions) {
      var registers = LivenessAnalysis.RegistersOf(instruction);
      if (registers.Writes.Contains(virtualId))
        return false;
      foreach (var operand in instruction.Operands)
        switch (operand) {
          case MOperand.Register { Reg: { IsVirtual: true } register } when register.VirtualId == virtualId:
            return false;
          case MOperand.Memory memory when Is(memory.Base, virtualId) || Is(memory.Index, virtualId)
              || Is(memory.Segment, virtualId):
            found = true;
            break;
        }
    }
    return found;
  }

  private static bool UsesAsAddress(MInstr instruction, int virtualId)
    => instruction.Operands.OfType<MOperand.Memory>()
      .Any(memory => Is(memory.Base, virtualId) || Is(memory.Index, virtualId) || Is(memory.Segment, virtualId));

  private static bool Is(MReg? register, int virtualId)
    => register is { IsVirtual: true } value && value.VirtualId == virtualId;

  private static MReg? Replace(MReg? register, int virtualId, MReg replacement)
    => Is(register, virtualId) ? replacement with { Size = register!.Value.Size } : register;

  /// <summary>
  /// Whether every use already has this value's definition inside its PREPARATION RUN - so
  /// rematerializing it again could not shorten anything.
  ///
  /// <para>
  /// The obvious test is physical adjacency ("is the definition the instruction immediately before the
  /// use"), and it is the reason the spill loop used to run for ever. <c>MOV [v_addr], v_const</c> reads
  /// a frame address and a constant, each is recomputable, and each can only be adjacent to the store
  /// if the other is not: putting either one beside it DISPLACES the other, which then looks unsettled
  /// and is rematerialized in its turn, one fresh virtual register per round and nothing ever
  /// converging. Adjacency was only ever a proxy for the property that matters - that the value's live
  /// range is as short as recomputing can make it - and it is the wrong proxy the moment an instruction
  /// has two recomputable operands.
  /// </para>
  /// <para>
  /// The run is the right one: an instruction that exists ONLY to prepare this use's operands does not
  /// lengthen anything the allocator cares about, so a definition standing anywhere inside it is
  /// settled. Two operands prepared for the same use are then BOTH settled and neither displaces the
  /// other - which is what turns the ping-pong into two rounds.
  /// </para>
  /// </summary>
  private static int UnsettledUses(ValueCensus census, MInstr definition, int virtualId) {
    if (census.PositionOf(definition) is not { } definedAt)
      return 0;
    var unsettled = 0;
    foreach (var use in census.UsesOf(virtualId)) {
      if (census.PositionOf(use) is not { } usedAt)
        continue;
      if (!ReferenceEquals(usedAt.Block, definedAt.Block) || definedAt.Index >= usedAt.Index
          || definedAt.Index < PreparationStart(census, usedAt.Block, usedAt.Index, keepBelow: -1))
        ++unsettled;
    }
    return unsettled;
  }

  /// <summary>
  /// Where the run of instructions that exist only to prepare the operands of the instruction at
  /// <paramref name="useIndex"/> begins - and so where the spiller inserts one more of them.
  ///
  /// <para>
  /// Inserting at the FRONT of the run rather than immediately before the use is the second half of the
  /// termination argument (<c>LinearScanAllocator.AdvanceSpiller</c>): nothing then lands between an
  /// already-settled definition and the use it was recomputed for, so settling one value never unsettles
  /// another and the count of unsettled values cannot go back up.
  /// </para>
  /// <para>
  /// <paramref name="keepBelow"/> is the value being moved, which the run may never be walked past: a
  /// preparation instruction is allowed to READ it (a chained <c>LEA</c> off an address that is itself
  /// being rematerialized), and inserting in front of that would put the new definition before a use
  /// the caller has not rewritten yet. -1 when there is nothing to keep below, which is the query form.
  /// </para>
  /// </summary>
  private static int PreparationStart(ValueCensus census, MBlock block, int useIndex, int keepBelow) {
    var use = block.Instructions[useIndex];
    var at = useIndex;
    while (at > 0 && census.PreparesOnly(block.Instructions[at - 1], use)
           && (keepBelow < 0 || !Mentions(block.Instructions[at - 1], keepBelow)))
      --at;
    return at;
  }

  /// <summary>
  /// Puts a freshly minted definition where it belongs for the use at <paramref name="useIndex"/> and
  /// answers the index it landed at, which the caller's descending scan resumes below.
  /// </summary>
  private static int InsertPreparation(ValueCensus census, MBlock block, int useIndex, int keepBelow,
      Func<int, MInstr> definition) {
    var at = PreparationStart(census, block, useIndex, keepBelow);
    block.Instructions.Insert(at, definition(at));   // the pending staging is the one AT the insertion point
    return at;
  }

  /// <summary>
  /// Where every value is defined and used, and where every instruction sits, taken once per spiller
  /// move. Both questions the settling rule asks - "does this instruction exist only to prepare that
  /// one's operands" and "is the definition inside the use's preparation run" - are otherwise a walk of
  /// the whole function EACH, which turns the measure into a quadratic on the function's size.
  ///
  /// <para>
  /// The positions are a snapshot and the definition/use counts are not: a move rewrites operands and
  /// inserts instructions as it goes, so <see cref="PositionOf"/> is only meaningful before one starts,
  /// while <see cref="PreparesOnly"/> stays true throughout - a move only ever adds fresh values, which
  /// the census does not know and therefore never mistakes for preparation.
  /// </para>
  /// </summary>
  private sealed class ValueCensus {

    private readonly Dictionary<int, (int Definitions, List<MInstr> Uses)> _values = [];
    private readonly Dictionary<MInstr, (MBlock Block, int Index)> _positions =
      new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, HashSet<MBlock>> _blocks = [];

    public static ValueCensus Of(X86MachineFunction function) {
      var census = new ValueCensus();
      var mentioned = new List<int>();
      foreach (var block in function.Blocks) {
        AllocatorWork.Walked(block.Instructions.Count);
        for (var i = 0; i < block.Instructions.Count; ++i) {
          var instruction = block.Instructions[i];
          census._positions[instruction] = (block, i);
          var writes = LivenessAnalysis.RegistersOf(instruction).Writes;
          Mentioned(instruction, mentioned);
          foreach (var value in mentioned) {
            if (!census._blocks.TryGetValue(value, out var blocks))
              census._blocks[value] = blocks = new(ReferenceEqualityComparer.Instance);
            blocks.Add(block);
            if (!census._values.TryGetValue(value, out var entry))
              census._values[value] = entry = (0, []);
            if (writes.Contains(value))
              census._values[value] = (entry.Definitions + 1, entry.Uses);
            else
              entry.Uses.Add(instruction);
          }
        }
      }
      return census;
    }

    public (MBlock Block, int Index)? PositionOf(MInstr instruction)
      => this._positions.TryGetValue(instruction, out var position) ? position : null;

    /// <summary>The blocks of <paramref name="function"/> naming <paramref name="value"/>, in their order.</summary>
    public IEnumerable<MBlock> BlocksNaming(X86MachineFunction function, int value)
      => this._blocks.TryGetValue(value, out var blocks) ? function.Blocks.Where(blocks.Contains) : [];

    /// <summary>Whether any block naming <paramref name="value"/> is in <paramref name="touched"/>.</summary>
    public bool NamedIn(int value, HashSet<MBlock> touched)
      => this._blocks.TryGetValue(value, out var blocks) && blocks.Overlaps(touched);

    /// <summary>Adds every block naming <paramref name="value"/> to <paramref name="touched"/>.</summary>
    public void Touch(int value, HashSet<MBlock> touched) {
      if (this._blocks.TryGetValue(value, out var blocks))
        touched.UnionWith(blocks);
    }

    public IReadOnlyList<MInstr> UsesOf(int value)
      => this._values.TryGetValue(value, out var entry) ? entry.Uses : [];

    public int DefinitionsOf(int value)
      => this._values.TryGetValue(value, out var entry) ? entry.Definitions : 0;

    /// <summary>
    /// Whether <paramref name="instruction"/> exists only to prepare an operand of <paramref name="use"/>:
    /// it defines exactly one virtual register, and that register is named nowhere else at all.
    /// </summary>
    public bool PreparesOnly(MInstr instruction, MInstr use) {
      if (instruction.Clobbers.Count > 0)
        return false;                            // it destroys registers, so standing in front of it costs something
      var writes = LivenessAnalysis.RegistersOf(instruction).Writes;
      return writes.Count == 1 && this._values.TryGetValue(writes[0], out var value)
        && value is { Definitions: 1, Uses.Count: 1 } && ReferenceEquals(value.Uses[0], use);
    }

    /// <summary>The virtual values the instruction names, each once - as an operand or inside an address.</summary>
    public static void Mentioned(MInstr instruction, List<int> into) {
      into.Clear();
      foreach (var operand in instruction.Operands)
        switch (operand) {
          case MOperand.Register { Reg: { IsVirtual: true } register }:
            Add(into, register.VirtualId);
            break;
          case MOperand.Memory memory:
            if (memory.Base is { IsVirtual: true } baseRegister)
              Add(into, baseRegister.VirtualId);
            if (memory.Index is { IsVirtual: true } indexRegister)
              Add(into, indexRegister.VirtualId);
            if (memory.Segment is { IsVirtual: true } segmentRegister)
              Add(into, segmentRegister.VirtualId);
            break;
        }
    }

    private static void Add(List<int> into, int value) {
      if (!into.Contains(value))
        into.Add(value);
    }
  }

  /// <summary>A reload of one value out of a memory cell, the shape three of the spiller's moves insert.</summary>
  private static MInstr Reload(MReg into, MOperand cell, IReadOnlyList<Asm.Reg> clobbers)
    => new(MOpcode.Mov, [new MOperand.Register(into), cell],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false),
      condition: null, clobbers: clobbers);

  /// <summary>
  /// The physical registers a pending call's argument staging has already filled at this point in the
  /// block - empty everywhere except between a call's first staging move and the <c>CALL</c> itself.
  ///
  /// <para>
  /// Anything INSERTED there has to claim them. The selector attaches this prefix to each staging move
  /// so that a value live ACROSS the sequence avoids the registers already loaded (see
  /// <c>InstructionSelector.StagingDestinations</c>) - but a value defined and consumed entirely
  /// INSIDE the sequence is live across none of those moves, so nothing spoke for it. The spiller puts
  /// values exactly there: rematerializing a frame address places its <c>LEA</c> immediately before the
  /// use, and a use is a staging move.
  /// </para>
  /// <para>
  /// This is how <c>pts(2) = pts(1)</c> lost its record. The memcpy's staging is
  /// <c>MOV DI,dest / MOV BX,SS / MOV SI,src / MOV DX,SS</c>; rematerializing the source address put
  /// <c>LEA v,[BP-30]</c> between the second and third, its one-instruction interval saw no clobber,
  /// and BX - holding the destination SEGMENT - was the first register free. rt_memcpy then wrote ten
  /// bytes into a segment made out of a frame offset, and the read-back printed the zeroes the frame
  /// prologue had left. Every instruction was defensible on its own.
  /// </para>
  /// <para>
  /// <b>A clobber list is not by itself evidence of staging</b>, and reading it as one is what declined
  /// <c>Vga_GetPixel</c> in the SVGA corpus. An inline-asm block declares the whole register file, so a
  /// backward walk that only stopped at a <c>CALL</c> went straight through one and reported all six
  /// registers as filled - which every instruction the spiller then inserted below the block claimed,
  /// leaving nothing for the <c>BYREF</c> pointer the body writes its result through. The staging run
  /// is bounded at both ends instead: there has to be a pending <c>CALL</c> ahead for anything to be
  /// staged FOR, and the walk back stops at the first instruction that is not a staging move.
  /// </para>
  /// </summary>
  private static IReadOnlyList<Asm.Reg> StagingFilledAt(MBlock block, int index) {
    if (!IsStagingForACall(block, index))
      return [];

    var filled = new List<Asm.Reg>();
    for (var j = index - 1; j >= 0; --j) {
      var instruction = block.Instructions[j];
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm)
        break;                                   // past the previous call, or out of the staging run
      foreach (var register in instruction.Clobbers)
        if (!filled.Contains(register))
          filled.Add(register);
    }
    return filled;
  }

  /// <summary>
  /// Whether a <c>CALL</c> is still ahead in this block with nothing but staging between - the
  /// condition for there being a pending call whose arguments anything here could be filling.
  /// </summary>
  private static bool IsStagingForACall(MBlock block, int index) {
    for (var j = index; j < block.Instructions.Count; ++j)
      switch (block.Instructions[j].Opcode) {
        case MOpcode.Call:
        case MOpcode.CallFar:
          return true;
        case MOpcode.InlineAsm:
          return false;                          // hand-written assembly is nobody's argument staging
      }
    return false;
  }

  /// <summary>The instruction's own clobbers plus whatever staging is pending where it is being placed.</summary>
  private static IReadOnlyList<Asm.Reg> WithPendingStaging(MBlock block, int index, IReadOnlyList<Asm.Reg> own) {
    var pending = StagingFilledAt(block, index);
    if (pending.Count == 0)
      return own;
    var all = new List<Asm.Reg>(own);
    foreach (var register in pending)
      if (!all.Contains(register))
        all.Add(register);
    return all;
  }

  /// <summary>Whether the instruction names the value anywhere - as an operand or inside a memory address.</summary>
  private static bool Mentions(MInstr instr, int virtualId) {
    foreach (var operand in instr.Operands)
      switch (operand) {
        case MOperand.Register { Reg: { IsVirtual: true } r } when r.VirtualId == virtualId:
        case MOperand.Memory { Base: { IsVirtual: true } b } when b.VirtualId == virtualId:
        case MOperand.Memory { Index: { IsVirtual: true } x } when x.VirtualId == virtualId:
        case MOperand.Memory { Segment: { IsVirtual: true } g } when g.VirtualId == virtualId:
          return true;
      }
    return false;
  }

  /// <summary>
  /// Rebuilds the definition into a fresh virtual register in front of every use, then drops the
  /// original. A fresh id is essential: liveness has one interval per id, so copying the same
  /// definition with the same destination would still leave one interval spanning all calls.
  /// </summary>
  private static void Rematerialize(X86MachineFunction function, ValueCensus census, MInstr definition, int virtualId) {
    var target = ((MOperand.Register)definition.Operands[0]).Reg;
    // only the blocks naming the value: a walk of the whole procedure per value is the square #997 removes
    var naming = census.BlocksNaming(function, virtualId).ToList();
    foreach (var block in naming)
      for (var i = block.Instructions.Count - 1; i >= 0; --i) {
        var instr = block.Instructions[i];
        if (ReferenceEquals(instr, definition) || !Mentions(instr, virtualId))
          continue;
        if (LivenessAnalysis.RegistersOf(instr).Writes.Contains(virtualId))
          continue;

        // The census identifies uses by instruction identity. Find the preparation point before
        // replacing that instruction, so the placement agrees with the liveness proof.
        var at = PreparationStart(census, block, i, virtualId);
        var fresh = MReg.Virtual(function.VirtualRegisterCount++, target.Size);
        function.MovedValues.Add(fresh.VirtualId);
        block.Instructions[i] = ReplaceMentions(instr, virtualId, fresh);
        var operands = definition.Operands.ToArray();
        operands[0] = new MOperand.Register(fresh);
        block.Instructions.Insert(at, new MInstr(definition.Opcode, operands,
          definition.Effect, definition.Condition, WithPendingStaging(block, at, definition.Clobbers)));
        i = at;
      }

    foreach (var block in naming)
      for (var i = 0; i < block.Instructions.Count; ++i)
        if (ReferenceEquals(block.Instructions[i], definition)) {
          block.Instructions.RemoveAt(i);          // the ORIGINAL, ahead of every copy inserted above
          return;
        }
  }

  /// <summary>
  /// Replaces one virtual value everywhere an instruction names it, including addresses - keeping the
  /// WIDTH each mention already had.
  ///
  /// <para>
  /// A virtual register can legitimately be named at two widths. Narrowing a word to a BYTE emits no
  /// instruction at all: the selector re-names the same virtual register at byte width, because the
  /// byte wanted is the low half of the word already holding it. Overwriting such a mention with the
  /// DEFINITION's width turns <c>MOV [di], al</c> into <c>MOV [di], ax</c> against a byte cell, which
  /// the assembler rejects outright - <c>f(i).A = i</c> for a BYTE field of a UDT array element, whose
  /// index keeps the counter live long enough to be split.
  /// </para>
  /// </summary>
  private static MInstr ReplaceMentions(MInstr instruction, int virtualId, MReg replacement) {
    var operands = instruction.Operands.Select(operand => operand switch {
      MOperand.Register { Reg: { IsVirtual: true } register } when register.VirtualId == virtualId
        => (MOperand)new MOperand.Register(replacement with { Size = register.Size }),
      MOperand.Memory memory => memory with {
        Base = Replace(memory.Base, virtualId, replacement),
        Index = Replace(memory.Index, virtualId, replacement),
        Segment = Replace(memory.Segment, virtualId, replacement),
      },
      _ => operand,
    }).ToArray();
    return new MInstr(instruction.Opcode, operands, instruction.Effect, instruction.Condition,
      instruction.Clobbers);
  }

  /// <summary>
  /// A local single-definition range can keep its register on each side of one call. The private
  /// frame cell is needed only between the last pre-call use and the first post-call use.
  /// Multiple definitions, control-flow edges and additional clobbers use the general spiller.
  /// </summary>
  internal static bool SplitLocalCallOne(X86MachineFunction function) {
    if (function.Blocks is not [var block] || block.Successors.Count != 0
        || block.Instructions.Any(i => i.Opcode == MOpcode.InlineAsm))
      return false;
    var instructions = block.Instructions;
    var calls = Enumerable.Range(0, instructions.Count)
      .Where(i => instructions[i].Opcode is MOpcode.Call or MOpcode.CallFar).ToArray();
    if (calls.Length == 0)
      return false;
    foreach (var interval in LivenessAnalysis.Compute(function)) {
      var id = interval.VirtualId;
      if (!calls.Any(at => interval.Start < at && at < interval.End)
          || function.MovedValues.Contains(id) || function.ArgumentLoads.Any(a => a.VirtualId == id)
          || !TryFindDefinitions(function, id, out var definitions, out var target)
          || definitions is not [var definition] || FindVirtualSize(function, id) != target.Size)
        continue;
      var from = instructions.IndexOf(definition);
      if (from != interval.Start || definition.Condition is not null || interval.End <= from)
        continue;
      var call = -1;
      var before = -1;
      var after = -1;
      var afterUses = 0;
      var safe = true;
      for (var i = from; i <= interval.End; ++i) {
        var instruction = instructions[i];
        if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar) {
          if (call >= 0 || Mentions(instruction, id) || instruction.Condition is not null
              || instruction.Clobbers.Count == 0) {
            safe = false;
            break;
          }
          call = i;
        } else if (instruction.Clobbers.Count > 0 || instruction.IsTerminator) {
          safe = false;
          break;
        } else if (i != from && Mentions(instruction, id)) {
          if (call < 0)
            before = i;
          else {
            if (after < 0)
              after = i;
            ++afterUses;
          }
        }
      }
      if (!safe || call < 0 || before < 0 || afterUses < 2)
        continue;
      SplitLocalCall(function, block, target, before, after, interval.End);
      return true;
    }
    return false;
  }

  private static void SplitLocalCall(X86MachineFunction function, MBlock block, MReg target,
      int before, int after, int end) {
    var instructions = block.Instructions;
    var fresh = MReg.Virtual(function.VirtualRegisterCount++, target.Size);
    var slot = function.StackSlots.Count;
    function.StackSlots.Add(StorageBytes(target.Size));
    var cell = new MOperand.StackSlot(slot, target.Size);
    for (var i = after; i <= end; ++i)
      if (Mentions(instructions[i], target.VirtualId))
        instructions[i] = ReplaceMentions(instructions[i], target.VirtualId, fresh);
    instructions.Insert(after, Reload(fresh, cell, WithPendingStaging(block, after, [])));
    instructions.Insert(before + 1, new MInstr(MOpcode.Mov, [cell, new MOperand.Register(target)],
      new MInstrEffect([], [1], false, false, false, true)));
    // Both halves are settled for the progress measure; the old id survives on the pre-call side.
    function.MovedValues.Add(target.VirtualId);
    function.MovedValues.Add(fresh.VirtualId);
  }

  /// <summary>
  /// Splits a range caught across a full-register clobber. That is the pressure this target creates all
  /// by itself - one <c>CALL</c> destroys every allocatable register - and the fresh ranges a split
  /// leaves usually no longer cross the call.
  ///
  /// <para>
  /// "Usually" is the whole difficulty, and it is why the offer is NOT restricted to values the spiller
  /// has not moved yet, as <see cref="SplitPressureOne"/> is: a definition that carries clobbers of its
  /// own leaves its store and its reload straddling one, so the fresh range crosses a clobber too and is
  /// offered again - and sometimes that second split is the one that lands, because the range it takes
  /// apart is a different range. Which of the two it is cannot be told from here, so it is told from the
  /// RESULT: <c>LinearScanAllocator.AdvanceSpiller</c> keeps a split of an already-moved value only when
  /// it removed a crossing, and discards a re-split that settled nothing - which is also why this is a
  /// separate move from the one below rather than its first half. A discarded move must leave the next
  /// KIND to be tried, and a caller cannot try what it cannot name.
  /// </para>
  /// </summary>
  internal static bool SplitCrossingOne(X86MachineFunction function) => SplitCrossingSome(function, 1) > 0;

  /// <summary>
  /// <see cref="SplitCrossingOne"/> up to <paramref name="limit"/> times from one census and one liveness,
  /// answering how many ranges it took apart (#997) - see <see cref="TrySplitLongest"/>.
  /// </summary>
  internal static int SplitCrossingSome(X86MachineFunction function, int limit) {
    ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
    var clobbers = GetClobberIndices(function);
    return TrySplitLongest(function, ValueCensus.Of(function), LivenessAnalysis.Compute(function)
      .Where(interval => CrossingsOf(clobbers, interval) > 0), limit);
  }

  /// <summary>
  /// Splits a range under plain pressure: no call anywhere near, simply more values wanted at once than
  /// there are registers. Four LONG accumulators are eight words on a six-register machine, and none of
  /// them can move to memory as it stands - a value loaded out of an array has a memory operand in its
  /// own defining instruction, so making it one too would be a memory-to-memory MOV. An explicit
  /// store/reload pair is two ordinary register-memory instructions and says the same thing.
  ///
  /// <para>
  /// Only values the spiller has not moved yet are offered. Pressure has no self-limiting shape at all -
  /// a range already taken apart is already as short as this move can make it - so a second attempt
  /// could only add another cell and another pair of moves.
  /// </para>
  /// </summary>
  internal static bool SplitPressureOne(X86MachineFunction function)
    => TrySplitLongest(function, ValueCensus.Of(function), LivenessAnalysis.Compute(function)
      .Where(interval => !function.MovedValues.Contains(interval.VirtualId)), 1) > 0;

  /// <summary>
  /// Splits the longest of the offered live ranges that can be split, if any can - the shared half of
  /// both splitting moves. Every definition writes the value to one frame cell; every use reloads it
  /// into its own fresh, instruction-local virtual register. Multiple definitions occur after phi
  /// elimination, where each predecessor copies its incoming value into the same virtual destination.
  /// This also handles shapes such as <c>MOV value,[array-element]</c>: direct spilling would require an
  /// illegal memory-to-memory MOV, while the explicit store/reloads are ordinary register-memory
  /// instructions.
  ///
  /// <para>
  /// Up to <paramref name="limit"/> ranges are taken apart from the one census and the one liveness
  /// (#997), and the count is the answer. Taking a range apart rewrites and inserts instructions only in
  /// the blocks that name its value, and what it inserts names only fresh values, so the census stays
  /// true of every value named in no block touched yet - and its range still crosses what it crossed.
  /// After the first, a range is therefore taken only when its value has not been moved before and no
  /// block naming it was touched in this call; what is left over is offered in the next round.
  /// </para>
  /// </summary>
  private static int TrySplitLongest(X86MachineFunction function, ValueCensus census,
      IEnumerable<LivenessAnalysis.LiveInterval> offered, int limit) {
    // A value the spiller has not moved yet is offered before one it has, whatever their lengths: taking
    // a range apart a second time is the move that may settle nothing at all, and the longest range in
    // the function is exactly the one most likely to have been taken apart already.
    var unmovedFirst = offered
      .OrderBy(interval => function.MovedValues.Contains(interval.VirtualId) ? 1 : 0);
    var profileCosts = ProfileGuidedSpillCost.Compute(function);
    var candidates = profileCosts is null
      ? unmovedFirst
        .ThenByDescending(interval => interval.End - interval.Start)
        .ThenBy(interval => interval.VirtualId)
      : unmovedFirst
        .ThenBy(interval => profileCosts.GetValueOrDefault(interval.VirtualId))
        .ThenByDescending(interval => interval.End - interval.Start)
        .ThenBy(interval => interval.VirtualId);

    var touched = new HashSet<MBlock>(ReferenceEqualityComparer.Instance);
    var split = 0;
    foreach (var interval in candidates) {
      if (split > 0
          && (function.MovedValues.Contains(interval.VirtualId)
            || census.NamedIn(interval.VirtualId, touched)))
        continue;
      var naming = census.BlocksNaming(function, interval.VirtualId).ToList();
      var argumentAt = function.ArgumentLoads.FindIndex(load => load.VirtualId == interval.VirtualId);
      if (argumentAt >= 0) {
        var load = function.ArgumentLoads[argumentAt];
        if (!TrySplitArgument(function, census, interval.VirtualId, load, naming))
          continue;
        census.Touch(interval.VirtualId, touched);
        if (++split == limit)
          return split;
        continue;
      }
      if (!TryFindDefinitions(function, interval.VirtualId, out var definitions, out var target, naming))
        continue;
      var definitionSet = new HashSet<MInstr>(definitions);

      var slot = function.StackSlots.Count;
      function.StackSlots.Add(StorageBytes(target.Size));
      var cell = new MOperand.StackSlot(slot, target.Size);

      foreach (var block in naming)
        for (var i = block.Instructions.Count - 1; i >= 0; --i) {
          var instruction = block.Instructions[i];
          if (definitionSet.Contains(instruction) || !Mentions(instruction, interval.VirtualId))
            continue;
          if (LivenessAnalysis.RegistersOf(instruction).Writes.Contains(interval.VirtualId))
            continue;

          var fresh = MReg.Virtual(function.VirtualRegisterCount++, target.Size);
          function.MovedValues.Add(fresh.VirtualId);
          block.Instructions[i] = ReplaceMentions(instruction, interval.VirtualId, fresh);
          i = InsertPreparation(census, block, i, interval.VirtualId,
            at => Reload(fresh, cell, WithPendingStaging(block, at, [])));
        }

      var stored = 0;
      foreach (var block in naming)
        for (var i = block.Instructions.Count - 1; i >= 0; --i) {
          var instruction = block.Instructions[i];
          if (!definitionSet.Contains(instruction))
            continue;
          var readsOldValue = LivenessAnalysis.RegistersOf(instruction).Reads.Contains(interval.VirtualId);
          var fresh = MReg.Virtual(function.VirtualRegisterCount++, target.Size);
          function.MovedValues.Add(fresh.VirtualId);
          block.Instructions[i] = ReplaceMentions(instruction, interval.VirtualId, fresh);
          block.Instructions.Insert(i + 1, new MInstr(MOpcode.Mov,
            [cell, new MOperand.Register(fresh)],
            new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
              ReadsMemory: false, WritesMemory: true)));
          if (readsOldValue)
            i = InsertPreparation(census, block, i, interval.VirtualId,
              at => Reload(fresh, cell, WithPendingStaging(block, at, [])));
          ++stored;
        }
      // Not a decline: the walk that found these definitions cannot lose one. The rewriting loop only
      // replaces instructions NOT in the definition set and inserts around them, and PreparationStart
      // refuses to walk past anything that mentions the value being moved.
      if (stored != definitions.Count)
        throw new BackendInvariantException("Spiller.SplitLiveRange",
          $"{definitions.Count} definitions of v{interval.VirtualId} were found and {stored} stored - "
            + "the rewriting between the two walks neither removes nor hides a definition");
      census.Touch(interval.VirtualId, touched);
      if (++split == limit)
        return split;
    }
    return split;
  }


  /// <summary>
  /// Reloads an immutable argument from its caller-owned cell immediately before every use. Direct
  /// parameter spilling cannot handle a use that already has a memory operand, but an explicit reload
  /// keeps the eventual instruction register-memory and gives every use its own short live range.
  /// </summary>
  private static bool TrySplitArgument(X86MachineFunction function, ValueCensus census, int virtualId,
      (int VirtualId, int ArgumentIndex, int ByteDelta) load, IReadOnlyList<MBlock> naming) {
    var instructions = naming.SelectMany(block => block.Instructions).ToList();
    if (instructions.Any(instruction => LivenessAnalysis.RegistersOf(instruction).Writes.Contains(virtualId)))
      return false;
    var size = FindVirtualSize(instructions, virtualId);
    if (size is null)
      return false;

    var found = false;
    foreach (var block in naming)
      for (var i = block.Instructions.Count - 1; i >= 0; --i) {
        var instruction = block.Instructions[i];
        if (!Mentions(instruction, virtualId))
          continue;
        var fresh = MReg.Virtual(function.VirtualRegisterCount++, size.Value);
        function.MovedValues.Add(fresh.VirtualId);
        block.Instructions[i] = ReplaceMentions(instruction, virtualId, fresh);
        i = InsertPreparation(census, block, i, virtualId, at => Reload(fresh,
          new MOperand.ParamCell(load.ArgumentIndex, load.ByteDelta, size.Value),
          WithPendingStaging(block, at, [])));
        found = true;
      }
    if (!found)
      return false;
    function.ArgumentLoads.Remove(load);
    return true;
  }

  private static MRegSize? FindVirtualSize(X86MachineFunction function, int virtualId)
    => FindVirtualSize(function.AllInstructions, virtualId);

  private static MRegSize? FindVirtualSize(IEnumerable<MInstr> instructions, int virtualId) {
    MRegSize? result = null;
    foreach (var instruction in instructions)
      foreach (var operand in instruction.Operands)
        switch (operand) {
          case MOperand.Register { Reg: { IsVirtual: true } register }
              when register.VirtualId == virtualId:
            result = Wider(result, register.Size);
            break;
          case MOperand.Memory memory when Is(memory.Base, virtualId):
            result = Wider(result, memory.Base!.Value.Size);
            break;
          case MOperand.Memory memory when Is(memory.Index, virtualId):
            result = Wider(result, memory.Index!.Value.Size);
            break;
          case MOperand.Memory memory when Is(memory.Segment, virtualId):
            result = Wider(result, memory.Segment!.Value.Size);
            break;
        }
    return result;
  }

  private static MRegSize Wider(MRegSize? left, MRegSize right)
    => left is null || StorageBytes(right) > StorageBytes(left.Value) ? right : left.Value;

  /// <summary>Global instruction indices carrying a physical-register clobber.</summary>
  private static List<int> GetClobberIndices(X86MachineFunction function) {
    var result = new List<int>();
    var index = 0;
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Clobbers.Count > 0)
        result.Add(index);
      ++index;
    }
    return result;
  }

  /// <summary>
  /// How many of the clobbering instructions lie strictly inside <paramref name="interval"/>. The indices
  /// come ascending from <see cref="GetClobberIndices"/>, so two binary searches answer it rather than a
  /// walk of every clobber per interval (#970).
  /// </summary>
  internal static int CrossingsOf(List<int> clobbers, LivenessAnalysis.LiveInterval interval)
    => interval.End - interval.Start < 2 ? 0 : FirstAbove(clobbers, interval.End - 1) - FirstAbove(clobbers, interval.Start);

  /// <summary>The position of the first index greater than <paramref name="value"/>.</summary>
  private static int FirstAbove(List<int> ascending, int value) {
    var (low, high) = (0, ascending.Count);
    while (low < high) {
      var middle = (low + high) >>> 1;
      if (ascending[middle] <= value)
        low = middle + 1;
      else
        high = middle;
    }
    return low;
  }

  /// <summary>Finds every compatible instruction defining a virtual value.</summary>
  private static bool TryFindDefinitions(X86MachineFunction function, int virtualId, out List<MInstr> definitions,
      out MReg target, IEnumerable<MBlock>? naming = null) {
    definitions = [];
    target = default;
    var instructions = naming?.SelectMany(block => block.Instructions) ?? function.AllInstructions;
    foreach (var instruction in instructions) {
      var registers = LivenessAnalysis.RegistersOf(instruction);
      if (!registers.Writes.Contains(virtualId))
        continue;
      var written = WrittenVirtualRegister(instruction, virtualId);
      if (written is null || definitions.Count > 0 && written.Reg.Size != target.Size)
        return false;
      target = written.Reg;
      definitions.Add(instruction);
    }
    return definitions.Count > 0;
  }

  private static MOperand.Register? WrittenVirtualRegister(MInstr instruction, int virtualId)
    => instruction.Effect.WrittenRegs
      .Select(index => instruction.Operands[index])
      .OfType<MOperand.Register>()
      .FirstOrDefault(register => register.Reg.IsVirtual && register.Reg.VirtualId == virtualId);

  internal static bool SpillOne(X86MachineFunction function) => SpillSome(function, 1) > 0;

  /// <summary>
  /// <see cref="SpillOne"/> up to <paramref name="limit"/> times from one liveness and one set of
  /// verdicts, answering how many values it moved (#997). A procedure with a value live across each of
  /// a thousand calls needs a thousand of these, and a liveness and a walk of the whole procedure for
  /// each is what made the allocator's time grow with the square of the procedure.
  ///
  /// <para>
  /// Moving a value to a cell rewrites only the instructions that name it, in place, so the ranking
  /// stays true of every other value: no instruction moves and no other range changes. What can change
  /// is a verdict - an instruction that now reads memory may refuse a second memory operand - so a
  /// value that shares an instruction with one already moved in this round is left for the next.
  /// </para>
  /// </summary>
  internal static int SpillSome(X86MachineFunction function, int limit) {
    ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
    var length = new Dictionary<int, int>();
    foreach (var interval in LivenessAnalysis.Compute(function))
      length[interval.VirtualId] = interval.End - interval.Start;

    var arguments = function.ArgumentLoads.ToDictionary(a => a.VirtualId, a => a);
    var values = function.AllInstructions
      .SelectMany(i => i.Operands)
      .OfType<MOperand.Register>()
      .Where(r => r.Reg.IsVirtual)
      .Select(r => r.Reg.VirtualId)
      .Distinct();
    var profileCosts = ProfileGuidedSpillCost.Compute(function);
    var candidates = profileCosts is null
      ? values
        .OrderByDescending(v => arguments.ContainsKey(v))          // a parameter's cell costs nothing
        .ThenByDescending(v => length.GetValueOrDefault(v))
        .ThenBy(v => v)
      : values
        .OrderBy(v => profileCosts.GetValueOrDefault(v))           // cold dynamic memory traffic first
        .ThenByDescending(v => arguments.ContainsKey(v))           // equal traffic: free parameter cell wins
        .ThenByDescending(v => length.GetValueOrDefault(v))        // equal traffic: relieve more pressure
        .ThenBy(v => v);

    var verdicts = SpillVerdicts.Of(function);
    // one round that may move several values finds each value's instructions from one walk
    var places = limit > 1 ? Places(function) : null;
    var shared = new HashSet<int>();
    var moved = 0;
    foreach (var virtualId in candidates) {
      if (!verdicts.CanSpill(virtualId, arguments.ContainsKey(virtualId)) || shared.Contains(virtualId))
        continue;
      var at = places?[virtualId];
      var named = at?.Select(place => place.Block.Instructions[place.Index]) ?? function.AllInstructions;
      var size = FindVirtualSize(named, virtualId) ?? MRegSize.Word;
      if (arguments.TryGetValue(virtualId, out var load)) {
        Rewrite(function, virtualId, new MOperand.ParamCell(load.ArgumentIndex, load.ByteDelta, size), at);
        function.ArgumentLoads.RemoveAll(a => a.VirtualId == virtualId);
      } else {
        function.StackSlots.Add(StorageBytes(size));
        Rewrite(function, virtualId, new MOperand.StackSlot(function.StackSlots.Count - 1, size), at);
      }
      if (++moved == limit)
        return moved;
      var mentioned = new List<int>();
      foreach (var (block, index) in at!) {
        ValueCensus.Mentioned(block.Instructions[index], mentioned);
        shared.UnionWith(mentioned);
      }
    }
    return moved;
  }

  /// <summary>Where each virtual value is named: the block and index of every instruction naming it.</summary>
  private static Dictionary<int, List<(MBlock Block, int Index)>> Places(X86MachineFunction function) {
    var places = new Dictionary<int, List<(MBlock Block, int Index)>>();
    var mentioned = new List<int>();
    foreach (var block in function.Blocks)
      for (var i = 0; i < block.Instructions.Count; ++i) {
        ValueCensus.Mentioned(block.Instructions[i], mentioned);
        foreach (var value in mentioned) {
          if (!places.TryGetValue(value, out var list))
            places[value] = list = [];
          list.Add((block, i));
        }
      }
    return places;
  }

  /// <summary>
  /// Which values may move to memory, answered for every value from ONE walk of the function (#970).
  ///
  /// <para>
  /// A value may move when every instruction naming it can take a frame cell where the register stood.
  /// That is a verdict per instruction and value, and a value is refused by the first instruction that
  /// refuses it - so the walk records, per value, whether any instruction refused it at all, and,
  /// separately, whether one WROTE it at its single register position, which refuses only a parameter
  /// (the caller's word is readable, never writable). Asking it once per candidate used to walk the
  /// whole function per candidate, which a long procedure paid once per value per spiller round.
  /// </para>
  /// </summary>
  internal sealed class SpillVerdicts {
    private readonly HashSet<int> _refused = [];
    private readonly HashSet<int> _writtenInPlace = [];

    private SpillVerdicts() { }

    /// <summary>Whether <paramref name="virtualId"/> can be rewritten to a cell everywhere it appears.</summary>
    public bool CanSpill(int virtualId, bool isArgument)
      => !this._refused.Contains(virtualId) && !(isArgument && this._writtenInPlace.Contains(virtualId));

    public static SpillVerdicts Of(X86MachineFunction function) {
      var verdicts = new SpillVerdicts();
      var positions = new Dictionary<int, List<int>>();
      foreach (var instr in function.AllInstructions) {
        positions.Clear();
        var memoryOperands = 0;
        for (var i = 0; i < instr.Operands.Count; ++i) {
          var operand = instr.Operands[i];
          if (IsMemory(operand))
            ++memoryOperands;
          switch (operand) {
            // a value used as a memory base/index needs a real register wherever it appears; the
            // segment is moved into ES in front of the access, and MOV ES, r16 wants the value in a
            // register there and then - it cannot be reached from a frame cell
            case MOperand.Memory mem:
              Refuse(verdicts._refused, mem.Base);
              Refuse(verdicts._refused, mem.Index);
              Refuse(verdicts._refused, mem.Segment);
              break;
            case MOperand.Register { Reg: { IsVirtual: true } r }:
              if (!positions.TryGetValue(r.VirtualId, out var at))
                positions[r.VirtualId] = at = [];
              at.Add(i);
              break;
          }
        }
        if (positions.Count == 0)
          continue;
        List<int>? writes = null;
        foreach (var (virtualId, at) in positions) {
          if (at.Count > 1) {
            verdicts._refused.Add(virtualId);    // one instruction, one memory operand
            continue;
          }
          writes ??= LivenessAnalysis.RegistersOf(instr).Writes;
          if (writes.Contains(virtualId))
            verdicts._writtenInPlace.Add(virtualId);
          var position = at[0];
          var legal = instr.Opcode switch {
            var op when _memoryCapable.Contains(op) => true,
            MOpcode.Push => position == 0,
            MOpcode.Cmovcc => position == 1,     // CMOV destination must remain a register
            MOpcode.Imul => position == 1,       // the destination of IMUL r16, r/m16 must be a register
            MOpcode.Movzx or MOpcode.Movsx => position == 1, // extensions require a register destination
            MOpcode.Idiv => position == 0,       // IDIV takes its divisor from memory as readily
            MOpcode.Shl or MOpcode.Shr or MOpcode.Sar => position == 0,   // shift a frame cell in place
            _ => false,
          };
          if (!legal || memoryOperands - (IsMemory(instr.Operands[position]) ? 1 : 0) > 0)
            verdicts._refused.Add(virtualId);
        }
      }
      return verdicts;
    }

    private static void Refuse(HashSet<int> refused, MReg? register) {
      if (register is { IsVirtual: true } named)
        refused.Add(named.VirtualId);
    }
  }

  private static void Rewrite(X86MachineFunction function, int virtualId, MOperand cell,
      IEnumerable<(MBlock Block, int Index)>? places = null) {
    places ??= function.Blocks
      .SelectMany(block => Enumerable.Range(0, block.Instructions.Count).Select(i => (block, i)));
    foreach (var (block, i) in places) {
      var instr = block.Instructions[i];
      var positions = Positions(instr, virtualId);
      if (positions.Count == 0)
        continue;
      var operands = instr.Operands.ToArray();
      var writes = LivenessAnalysis.RegistersOf(instr).Writes.Contains(virtualId);
      foreach (var at in positions) {
        var size = ((MOperand.Register)operands[at]).Reg.Size;
        operands[at] = WithSize(cell, size);
      }
      // the descriptor's read/write indices still describe the same operand positions; the operand
      // simply stops naming a register there, and the instruction now touches memory
      block.Instructions[i] = new MInstr(instr.Opcode, operands,
        instr.Effect with { ReadsMemory = true, WritesMemory = instr.Effect.WritesMemory || writes },
        instr.Condition, instr.Clobbers);
      }
  }

  private static List<int> Positions(MInstr instr, int virtualId) {
    var positions = new List<int>();
    for (var i = 0; i < instr.Operands.Count; ++i)
      if (instr.Operands[i] is MOperand.Register { Reg: { IsVirtual: true } r } && r.VirtualId == virtualId)
        positions.Add(i);
    return positions;
  }

  private static bool IsMemory(MOperand operand) => operand.IsMemoryAccess();

  private static MOperand WithSize(MOperand cell, MRegSize size) => cell switch {
    MOperand.StackSlot stack => stack with { Size = size },
    MOperand.ParamCell parameter => parameter with { Size = size },
    _ => cell,
  };

  private static int StorageBytes(MRegSize size) => size switch {
    MRegSize.Byte => 1,
    MRegSize.Word => 2,
    MRegSize.Dword => 4,
    MRegSize.Qword => 8,
    MRegSize.Tbyte => 10,
    _ => throw new BackendInvariantException("Spiller.StorageBytes",
      $"MRegSize.{size} has no storage width, and the five members above are the whole enum"),
  };
}
