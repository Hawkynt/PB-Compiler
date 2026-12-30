using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Local stack-slot forwarding and dead private spill-store elimination after allocation. Forwarding is conservative:
/// facts never cross a basic-block boundary, call, inline assembly, or unknown memory write, and a
/// register-backed fact dies as soon as that physical register or an overlapping subregister is
/// overwritten. Only stack slots appended by allocation/spilling are eligible; selector-owned frame
/// cells are outside the pass.
/// </summary>
public static class LateLoadStoreOptimization {

  public static int Run(X86MachineFunction function, IReadOnlyDictionary<int, Reg> allocation) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(allocation);
    if (!MachineOptimizationState.TryGetFirstSpillSlot(function, out var firstSpillSlot))
      return 0;

    var changed = 0;
    foreach (var block in function.Blocks)
      changed += RunBlock(block, allocation, firstSpillSlot);
    // Forwarding can erase the final reader of a spill, even without a later overwrite.
    return changed + RemoveUnreadStores(function, allocation, firstSpillSlot);
  }

  private static int RemoveUnreadStores(X86MachineFunction function, IReadOnlyDictionary<int, Reg> allocation,
      int firstSpillSlot) {
    if (firstSpillSlot >= function.StackSlots.Count)
      return 0;
    var observed = new Dictionary<int, HashSet<SlotKey>>();
    var addressTaken = new HashSet<int>();
    // Count surviving observations over the entire function, not layout order or just CFG edges:
    // an error-handler transfer or loop back-edge can reach a reader outside the current block.
    foreach (var instruction in function.AllInstructions) {
      if (HasOpaqueFrameAccess(instruction, allocation))
        return 0;
      var isStore = IsRemovableStore(instruction, allocation, firstSpillSlot, out _);
      for (var i = 0; i < instruction.Operands.Count; ++i) {
        if (instruction.Operands[i] is not MOperand.StackSlot slot)
          continue;
        var key = SlotKey.Of(slot);
        // Even a selector-owned access outside its slot could overlap private storage.
        if (slot.Index < 0 || slot.Index >= function.StackSlots.Count
            || !key.IsWithin(function.StackSlots[slot.Index]))
          return 0;
        if (slot.Index < firstSpillSlot || (isStore && i == 0))
          continue;
        if (instruction.Opcode == MOpcode.Lea) {
          addressTaken.Add(slot.Index);
          continue;
        }
        // Every other mention may read the cell, including PUSH and read-modify-write.
        if (!observed.TryGetValue(slot.Index, out var ranges))
          observed.Add(slot.Index, ranges = []);
        ranges.Add(key);
      }
    }

    var changed = 0;
    foreach (var block in function.Blocks)
      changed += block.Instructions.RemoveAll(instruction =>
        IsRemovableStore(instruction, allocation, firstSpillSlot, out var slot)
        && !addressTaken.Contains(slot.Index)
        && (!observed.TryGetValue(slot.Index, out var ranges) || !ranges.Any(SlotKey.Of(slot).Overlaps)));
    return changed;
  }

  private static bool IsRemovableStore(MInstr instruction, IReadOnlyDictionary<int, Reg> allocation,
      int firstSpillSlot, out MOperand.StackSlot slot)
    => TryStore(instruction, allocation, firstSpillSlot, out slot, out _)
       && instruction.Condition is null && instruction.Clobbers.Count == 0
       && !instruction.Effect.ReadsFlags && !instruction.Effect.WritesFlags;

  private static bool HasOpaqueFrameAccess(MInstr instruction, IReadOnlyDictionary<int, Reg> allocation) {
    if (instruction.Opcode == MOpcode.InlineAsm)
      return true;
    // Raw addressing has no slot identity; an explicit frame/stack register may expose the frame.
    if (instruction.Operands.Any(operand => operand is MOperand.Memory
        || operand is MOperand.Register register
          && ResolveForEmission(register.Reg, allocation) is Reg.BP or Reg.SP or Reg.EBP or Reg.ESP))
      return true;
    // The ordinary ABI's implicit stack accesses do not name allocated frame cells. Other
    // unaccounted-for memory effects are not evidence that the private bytes are invisible.
    return (instruction.Effect.ReadsMemory || instruction.Effect.WritesMemory)
      && !instruction.Operands.Any(operand => operand.IsMemoryAccess())
      && instruction.Opcode is not (MOpcode.Call or MOpcode.CallFar or MOpcode.Push or MOpcode.Pop or MOpcode.Ret
        or MOpcode.JmpIndexed);
  }

  private static int RunBlock(MBlock block, IReadOnlyDictionary<int, Reg> allocation, int firstSpillSlot) {
    var known = new Dictionary<SlotKey, KnownValue>();
    var output = new List<MInstr?>();
    var changed = 0;

    foreach (var original in block.Instructions) {
      var emitted = original;
      var omit = false;

      if (TryLoad(original, firstSpillSlot, out var loadDestination, out var loadSlot)) {
        var key = SlotKey.Of(loadSlot);
        if (known.TryGetValue(key, out var value)) {
          var destination = ResolveForEmission(loadDestination, allocation);
          if (value.Source is MOperand.Register { Reg: var held } && destination is { } d && held.Physical == d) {
            omit = true;
          } else {
            emitted = new MInstr(MOpcode.Mov,
              [new MOperand.Register(loadDestination), value.Source],
              new MInstrEffect(WrittenRegs: [0], ReadRegs: value.Source is MOperand.Register ? [1] : [],
                ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false));
          }
          ++changed;
        } else {
          // A differently-sized access to the same spill slot is a real memory read. It cannot be
          // forwarded from an exact-value fact, but it must still keep an overlapping earlier store
          // alive against a later overwrite.
          MarkOverlappingReads(known, key);
        }
      } else if (TryStore(original, allocation, firstSpillSlot, out var storeSlot, out var source)) {
        var key = SlotKey.Of(storeSlot);
        InvalidateOverlaps(known, key, keepExact: true);
        if (known.TryGetValue(key, out var previous) && SameValue(previous.Source, source)) {
          omit = true;
          ++changed;
        } else {
          if (known.TryGetValue(key, out previous) && !previous.ReadSinceStore && previous.StoreOutputIndex >= 0
              && previous.StoreOutputIndex < output.Count && output[previous.StoreOutputIndex] is not null) {
            output[previous.StoreOutputIndex] = null;
            ++changed;
          }
          known[key] = new(source, output.Count, ReadSinceStore: false);
        }
      } else {
        foreach (var slot in original.Operands.OfType<MOperand.StackSlot>())
          MarkOverlappingReads(known, SlotKey.Of(slot));

        if (original.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm || original.IsTerminator)
          known.Clear();
        else if (original.Effect.WritesMemory)
          known.Clear();
      }

      if (!omit)
        output.Add(emitted);

      if (!omit)
        InvalidateWrittenRegisters(emitted, known, allocation);
    }

    if (changed == 0)
      return 0;
    block.Instructions.Clear();
    block.Instructions.AddRange(output.OfType<MInstr>());
    return changed;
  }

  private static bool TryLoad(MInstr instruction, int firstSpillSlot,
      out MReg destination, out MOperand.StackSlot slot) {
    if (instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.Register { Reg: var register }, MOperand.StackSlot stack]
        && stack.Index >= firstSpillSlot
        && (register.IsVirtual || !register.Physical.IsSegment())) {   // the emitter reloads ES on its own account
      destination = register;
      slot = stack;
      return true;
    }
    destination = default;
    slot = null!;
    return false;
  }

  private static bool TryStore(MInstr instruction, IReadOnlyDictionary<int, Reg> allocation, int firstSpillSlot,
      out MOperand.StackSlot slot, out MOperand source) {
    if (instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.StackSlot stack, MOperand.Immediate immediate]
        && stack.Index >= firstSpillSlot) {
      slot = stack;
      source = immediate;
      return true;
    }
    if (instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.StackSlot target, MOperand.Register { Reg: var register }]
        && target.Index >= firstSpillSlot
        && ResolveForEmission(register, allocation) is { } physical) {
      slot = target;
      source = new MOperand.Register(MReg.Physical_(physical, register.Size));
      return true;
    }
    slot = null!;
    source = null!;
    return false;
  }

  private static void InvalidateWrittenRegisters(MInstr instruction, Dictionary<SlotKey, KnownValue> known,
      IReadOnlyDictionary<int, Reg> allocation) {
    var written = new HashSet<Reg>(instruction.Clobbers);
    foreach (var operandIndex in instruction.Effect.WrittenRegs)
      if (operandIndex >= 0 && operandIndex < instruction.Operands.Count
          && instruction.Operands[operandIndex] is MOperand.Register { Reg: var register }
          && ResolveForEmission(register, allocation) is { } physical)
        written.Add(physical);
    if (written.Count == 0)
      return;

    foreach (var key in known.Where(pair => pair.Value.Source is MOperand.Register { Reg: var register }
        && written.Any(write => RegistersOverlap(register.Physical, write))).Select(pair => pair.Key).ToArray())
      known.Remove(key);
  }

  private static void InvalidateOverlaps(Dictionary<SlotKey, KnownValue> known, SlotKey written, bool keepExact) {
    foreach (var key in known.Keys.Where(key => key.Overlaps(written) && (!keepExact || key != written)).ToArray())
      known.Remove(key);
  }

  private static void MarkOverlappingReads(Dictionary<SlotKey, KnownValue> known, SlotKey read) {
    foreach (var key in known.Keys.Where(key => key.Overlaps(read)).ToArray())
      known[key] = known[key] with { ReadSinceStore = true };
  }

  private static bool SameValue(MOperand left, MOperand right) => (left, right) switch {
    (MOperand.Immediate a, MOperand.Immediate b) => a.Value == b.Value,
    (MOperand.Register a, MOperand.Register b) => a.Reg.Physical == b.Reg.Physical && a.Reg.Size == b.Reg.Size,
    _ => false,
  };

  /// <summary>
  /// Resolves the register exactly as the hosted target machine emitter will name it. Byte virtuals are
  /// allocated in AX/CX/DX/BX but emitted through their low-byte aliases AL/CL/DL/BL; keeping that
  /// distinction here is what lets the value facts participate in precise physical-alias tracking.
  /// </summary>
  private static Reg? ResolveForEmission(MReg register, IReadOnlyDictionary<int, Reg> allocation) {
    var physical = register.IsVirtual
      ? allocation.TryGetValue(register.VirtualId, out var allocated) ? allocated : (Reg?)null
      : register.Physical;
    if (physical is not { } resolved)
      return null;
    if (register.Size != MRegSize.Byte || resolved.IsByte())
      return resolved;
    return resolved switch {
      Reg.AX => Reg.AL,
      Reg.CX => Reg.CL,
      Reg.DX => Reg.DL,
      Reg.BX => Reg.BL,
      _ => null,
    };
  }

  /// <summary>
  /// Whether two architectural register names cover at least one common bit. x86 names several
  /// slices of the same storage independently (AL/AH/AX/EAX, etc.), so equality of <see cref="Reg"/>
  /// is insufficient after register allocation.
  /// </summary>
  private static bool RegistersOverlap(Reg left, Reg right) {
    if (left == right)
      return true;
    return RegisterSlice.TryOf(left, out var a) && RegisterSlice.TryOf(right, out var b) && a.Overlaps(b);
  }

  private readonly record struct RegisterSlice(int Bank, int FirstBit, int EndBit) {
    public static bool TryOf(Reg register, out RegisterSlice slice) {
      var index = register.Index();
      if (register.IsByte()) {
        slice = index < 4 ? new(index, 0, 8) : new(index - 4, 8, 16);
        return true;
      }
      if (register.IsWord()) {
        slice = new(index, 0, 16);
        return true;
      }
      if (register.IsDword()) {
        slice = new(index, 0, 32);
        return true;
      }
      slice = default;
      return false;
    }

    public bool Overlaps(RegisterSlice other)
      => this.Bank == other.Bank && this.FirstBit < other.EndBit && other.FirstBit < this.EndBit;
  }

  private readonly record struct SlotKey(int Index, int Disp, MRegSize Size) {
    public static SlotKey Of(MOperand.StackSlot slot) => new(slot.Index, slot.Disp, slot.Size);

    public bool IsWithin(int slotSize) => this.Disp >= 0 && (long)this.Disp + Bytes(this.Size) <= slotSize;

    public bool Overlaps(SlotKey other) {
      if (this.Index != other.Index)
        return false;
      var thisEnd = this.Disp + Bytes(this.Size);
      var otherEnd = other.Disp + Bytes(other.Size);
      return this.Disp < otherEnd && other.Disp < thisEnd;
    }

    private static int Bytes(MRegSize size) => size switch {
      MRegSize.Byte => 1,
      MRegSize.Word => 2,
      MRegSize.Dword => 4,
      MRegSize.Qword => 8,
      MRegSize.Tbyte => 10,
      _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };
  }

  private readonly record struct KnownValue(MOperand Source, int StoreOutputIndex, bool ReadSinceStore);
}
