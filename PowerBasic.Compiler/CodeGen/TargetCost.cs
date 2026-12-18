using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.CodeGen;

/// <summary>The microarchitecture floor a program is compiled for (the <c>$CPU</c> family).</summary>
/// <remarks>
/// Ordered by generation, so ordinal comparison is meaningful (<c>tier &gt;= CpuTier.I80486</c>).
/// The genuine PBC 3.50 <c>$CPU</c> metastatement selects only 8086/80386/80486/80586; 80286 and the
/// P6 core are modelled so a cost query can reason about the whole span the emitters could target, even
/// where no metastatement names them today.
/// </remarks>
public enum CpuTier {
  I8086 = 0,
  I80286 = 1,
  I80386 = 2,
  I80486 = 3,
  Pentium = 4,   // 80586, in-order U/V pairing
  P6 = 5,        // Pentium Pro / II / III core: out-of-order, deep misprediction penalty
}

/// <summary>What the optimizer is being asked to minimise (the <c>$OPTIMIZE SIZE|SPEED</c> objective).</summary>
public enum CostObjective {
  /// <summary>No explicit objective - the neutral default that keeps faithful output.</summary>
  Balanced = 0,
  Size = 1,
  Speed = 2,
}

/// <summary>Execution classes distinguished by the existing instruction descriptors.</summary>
internal enum ScheduleOperation {
  Integer,
  Address,
  Multiply,
  X87,
}

/// <summary>Representative result latency, alternative execution ports, occupancy and address demand.</summary>
internal readonly record struct InstructionScheduleCost(int Latency, int Ports, int Occupancy, int AddressCycles);

/// <summary>
/// O0174 - the per-target cost model. An optimization is only an optimization on a particular machine,
/// and the targets this compiler emits for span four decades of contradictory rules (docs/optimizations/O0174):
/// 8-bit sub-register packing wins on an 8086 and stalls a P6; keeping a CMP adjacent to its branch is
/// profitable on Core-era targets and wasted on an 8086. This is the single query interface the profitability-gated
/// passes call instead of hard-coding a threshold - <see cref="PreferBranchless"/>, <see cref="Mul16Cycles"/>,
/// <see cref="SubRegisterPackingProfitable"/> and friends - parameterised by the <see cref="CpuTier"/> floor
/// and the <see cref="CostObjective"/>.
/// </summary>
/// <remarks>
/// The model emits nothing; it only answers questions, so consulting it can never change output on its own -
/// the golden gate is unaffected until a pass acts on an answer, and every such pass is itself
/// <c>Optimize</c>-gated. Cycle figures are representative period numbers for the named core (Intel timing
/// tables): exactness is not the point, the ordering of the trade-offs across tiers is.
/// </remarks>
public sealed partial class TargetCost : IIrArithmeticCostModel, IIrCallCostModel, IIrLoopCostModel {
  // Fog's P6 tables: MOV r,m = one micro-op; MOV m,r = two.
  private const int _P6_SCALAR_COPY_WORK = 3;
  private const int _P6_INLINE_COPY_BUDGET = 24;
  /// <summary>Maximum simple instructions decoded or paired per cycle on the represented core.</summary>
  public int DecodeWidth => this.Tier switch {
    CpuTier.Pentium => 2,
    CpuTier.P6 => 3,
    _ => 1,
  };
  /// <summary>O0380: hot procedure entries may use fetch alignment on 486+ unless optimizing for size.</summary>
  public bool AlignHotFunctions => this.Tier >= CpuTier.I80486 && this.Objective != CostObjective.Size;
  /// <summary>Representative hosted x86 instruction TLB; real-mode targets do not use this model.</summary>
  public static (int PageSize, int Entries) HostedInstructionTlb => (4096, 32);

  public CpuTier Tier { get; }
  public CostObjective Objective { get; }

  private readonly RuntimeCpuFeatures _features;

  public TargetCost(CpuTier tier, CostObjective objective) : this(tier, objective, RuntimeCpuFeatures.None) { }

  private TargetCost(CpuTier tier, CostObjective objective, RuntimeCpuFeatures features) {
    this.Tier = tier;
    this.Objective = objective;
    this._features = features;
  }

  /// <summary>
  /// O0099: chooses a bit-test over an eligible dense table for a scattered set reaching one arm.
  /// The span includes holes and both endpoints; the caller checks density and destination count.
  /// </summary>
  public bool PreferBitTestDispatch(int span) {
    if (span is < 5 or > 32 || (span > 16 && this.Tier < CpuTier.I80386))
      return false;

    if (this.Objective == CostObjective.Size) {
      // Common normalization and bounds check cancel. Include the outgoing branches in the mask
      // budget and the actual embedded data in the table budget (two slots: member and default).
      var maskBytes = span <= 16 ? 15 : 22;
      var tableBytes = 12 + span + 4;
      return maskBytes < tableBytes;
    }

    if (this.Objective != CostObjective.Speed)
      return false;
    if (this.Tier != CpuTier.I8086)
      return true; // later cores retain the mask preference: no indexed load or indirect transfer

    // Intel 8086 timings: register SHR CL is 8 + 4 per count, and JMP [BX+disp] is 18 + 9 EA.
    // Compare worst-case member paths after the shared guard; an early-out costs the same.
    var maskCycles = 2 + 4 + 8 + 4 * (span - 1) + 4 + 16;
    const int tableCycles = 2 + 2 + 18 + 9;
    return maskCycles < tableCycles;
  }

  /// <summary>
  /// O0087: compare a one-instruction recipe per use against the original spill definition and
  /// additional bytes at each use. On early SPEED targets, avoiding a memory access takes priority.
  /// Otherwise prefer the smaller estimated encoding, including on a tie.
  /// </summary>
  public bool PreferRematerialization(int useCount, int recipeBytes, int spillDefinitionBytes, int spillUseBytes) {
    if (useCount <= 0 || recipeBytes <= 0 || spillDefinitionBytes <= 0 || spillUseBytes <= 0)
      return false;
    return this.Objective == CostObjective.Speed && this.PrefetchBound
      || (long)useCount * recipeBytes <= spillDefinitionBytes + (long)useCount * spillUseBytes;
  }

  /// <summary>
  /// Representative L1 data-cache line width for locality costing; zero denotes no modeled cache.
  /// The 486 has a 16-byte line, the Pentium and P6 have 32-byte lines.
  /// </summary>
  public int LoopCacheLineBytes => this.Tier switch {
    <= CpuTier.I80386 => 0,
    CpuTier.I80486 => 16,
    _ => 32,
  };

  /// <summary>
  /// O0122 locality score in fractional bytes per access. A cache-line-sized stride saturates
  /// at one line; consecutive elements receive a lane discount when packed execution is available.
  /// This ranks alternatives, not cycle counts or guaranteed vectorization.
  /// </summary>
  public ulong LoopAccessCost(ulong stride, int accessBytes, int vectorBytes) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accessBytes);
    ArgumentOutOfRangeException.ThrowIfNegative(vectorBytes);

    var line = this.LoopCacheLineBytes;
    var bytes = line > 0 ? Math.Min(stride, (ulong)line) : stride;
    var score = bytes > ulong.MaxValue / 256 ? ulong.MaxValue : bytes * 256;
    return stride == (ulong)accessBytes && vectorBytes > accessBytes
      ? Math.Max(1UL, score / (ulong)(vectorBytes / accessBytes))
      : score;
  }

  /// <summary>Representative L1 instruction (unified on 486) cache geometry for SPEED layout.</summary>
  public (int Size, int Associativity, int LineSize)? InstructionCache => this.Objective != CostObjective.Speed
    ? null
    : this.Tier switch {
      CpuTier.I80486 => (8192, 4, 16),
      CpuTier.Pentium => (8192, 2, 32),
      CpuTier.P6 => (8192, 4, 32),
      _ => null,
    };

  /// <summary>Instruction-cache line bytes for the modeled on-chip caches; zero if not modeled.</summary>
  public int InstructionCacheLineBytes => this.Tier switch {
    CpuTier.I80486 => 16,
    >= CpuTier.Pentium => 32,
    _ => 0,
  };

  /// <summary>True while the machine has no dynamic branch predictor - every conditional branch resolves the
  /// same whether taken or not, so a not-taken branch is nearly free and branchless mask arithmetic buys
  /// nothing but extra bytes. The 8086/286/386 are all statically, cheaply mispredicted; the 486 gains a
  /// tiny BTB, the Pentium a real predictor.</summary>
  public bool NoBranchPredictor => this.Tier <= CpuTier.I80386;

  /// <summary>Cycles thrown away by a mispredicted conditional branch on this core - the payoff a branchless
  /// form has to recover. Zero where there is no predictor (a taken branch just refills the prefetch queue,
  /// already counted as bytes); a few cycles on the in-order Pentium; a deep flush on the out-of-order P6.</summary>
  public int BranchMispredictPenalty => this.Tier switch {
    <= CpuTier.I80386 => 0,
    CpuTier.I80486 => 2,
    CpuTier.Pentium => 4,
    _ => 15,
  };

  /// <summary>True when the front end is bounded by instruction-fetch bandwidth, so fewer instruction bytes
  /// are the dominant win - the 8086/186/286 4- to 6-byte prefetch queue behind a slow bus. From the 386 on,
  /// the wider bus and caches move the bottleneck to execution.</summary>
  public bool PrefetchBound => this.Tier <= CpuTier.I80286;

  /// <summary>Prefer a hot fall-through trace for SPEED, for prefetch locality on early cores
  /// and for instruction locality and branch prediction on later ones.</summary>
  public bool PreferProbabilityLayout => this.Objective == CostObjective.Speed;

  /// <summary>
  /// The widest scalar memory access O0339 may ask the x86-16 back end to open-code. The 8086/286
  /// have 16-bit general registers; the 386 introduced the operand-size-prefixed 32-bit MOV forms.
  /// </summary>
  public int MemoryScalarBits => this.Tier >= CpuTier.I80386 ? 32 : 16;

  /// <summary>Narrow only when the original spans more than one native scalar.</summary>
  public bool PreferDemandedIntegerNarrowing(int originalBits, int narrowedBits)
    => originalBits > this.MemoryScalarBits && narrowedBits < originalBits;
  /// <summary>O0142: twice the representative Pentium III L1 data cache. The caller must separately
  /// prove native SSE support and ordinary RAM; this is a conservative policy, not a hardware probe.</summary>
  public int? NonTemporalStoreThresholdBytes =>
    this.Tier >= CpuTier.P6 && this.Objective == CostObjective.Speed ? 32 * 1024 : null;

  /// <summary>
  /// Maximum scalar stores an inlined constant-size memcpy may spend (O0339). This is deliberately a
  /// STORE count, matching LLVM TargetLowering's contract; memcpy's paired loads are priced implicitly.
  /// Later cores tolerate more straight-line work, while SIZE clamps the wider tiers before code growth
  /// starts competing with the existing REP/runtime forms.
  /// </summary>
  public int MaxStoresPerMemcpy {
    get {
      var byTier = this.Tier switch {
        CpuTier.I8086 => 3,
        CpuTier.I80286 => 4,
        CpuTier.I80386 => 4,
        CpuTier.I80486 => 6,
        CpuTier.Pentium => 8,
        _ => _P6_INLINE_COPY_BUDGET / _P6_SCALAR_COPY_WORK,
      };
      return this.Objective == CostObjective.Size ? Math.Min(byTier, 4) : byTier;
    }
  }

  /// <summary>
  /// Maximum stores an inlined constant-byte memset may spend (O0339). A constant byte can be splatted
  /// at compile time into the target's widest scalar; dynamic-byte fills remain byte-wise and keep their
  /// separate four-store ceiling in the pass because manufacturing a repeated runtime word/dword is work.
  /// </summary>
  public int MaxStoresPerMemset {
    get {
      var byTier = this.Tier switch {
        CpuTier.I8086 => 4,
        CpuTier.I80286 => 6,
        CpuTier.I80386 => 8,
        CpuTier.I80486 => 12,
        _ => 16,
      };
      return this.Objective == CostObjective.Size ? Math.Min(byTier, 8) : byTier;
    }
  }

  /// <summary>
  /// O0100: price a key-verified hash against the existing tree and, if eligible, the dense table.
  /// The score combines representative worst-path cycles with a static footprint surcharge; these
  /// are relative estimates, not measured latencies. A tie keeps the existing alternative.
  /// </summary>
  internal bool PreferPerfectHash(int caseCount, int hashSlots, long denseSpan, bool wide) {
    if (this.Objective != CostObjective.Speed)
      return false;

    var (treeStep, hashCycles, tableCycles, guardCycles) = this.Tier switch {
      CpuTier.I8086 => (12, 36, 28, 8),
      CpuTier.I80286 => (9, 27, 21, 6),
      CpuTier.I80386 => (6, 18, 14, 4),
      CpuTier.I80486 => (3, 9, 7, 3),
      _ => (2, 6, 5, 2),
    };
    var footprintUnit = this.PrefetchBound ? 16 : 32;
    long Footprint(long bytes) => (bytes + footprintUnit - 1) / footprintUnit;

    var levels = System.Numerics.BitOperations.Log2((uint)caseCount) + 1;
    var tree = (long)levels * (treeStep + this.BranchMispredictPenalty / 2)
      + Footprint(10L * caseCount);
    var hash = hashCycles + (wide ? guardCycles : 0)
      + Footprint(24L + 4L * hashSlots + (wide ? 8 : 0));
    if (hash >= tree)
      return false;

    return denseSpan == 0 || hash < tableCycles + (wide ? guardCycles : 0)
      + Footprint(16L + 2L * denseSpan + (wide ? 8 : 0));
  }

  /// <summary>
  /// Native unit width for a medium, exact-width SPEED transfer that exceeds the scalar budget.
  /// Return zero for the ordinary byte-count ABI. The upper bound keeps large transfers on the
  /// existing bulk runtime (including its optional vector prefix); this is a static estimate.
  /// </summary>
  internal int MemoryBlockUnitBytes(int byteCount, bool fill) {
    var width = this.MemoryScalarBits / 8;
    var budget = fill ? this.MaxStoresPerMemset : this.MaxStoresPerMemcpy;
    return this.Objective == CostObjective.Speed && byteCount <= 128
      && byteCount > budget * width && byteCount % width == 0 ? width : 0;
  }

  /// <summary>
  /// O0335: independently price the verified data lookup against a half-table linear scan.
  /// Representative costs include two dependent indexed reads, the mask, the shift and a
  /// comparison/branch. This is a conservative estimate, not a measured timing guarantee.
  /// The small low-bit case already has compact switch lowering.
  /// </summary>
  public bool PreferDataPerfectHash(int keyCount, int slotCount, int shift) {
    if (this.Objective != CostObjective.Speed || keyCount is < 8 or > 256
        || slotCount < keyCount || slotCount > 2 * keyCount
        || (slotCount & (slotCount - 1)) != 0 || shift is < 0 or > 15
        || shift == 0 && keyCount < 16)
      return false;
    var load = this.Tier switch {
      CpuTier.I8086 => 12,
      CpuTier.I80286 => 7,
      CpuTier.I80386 => 4,
      _ => 3,
    };
    var arithmetic = this.PrefetchBound ? 3 : 1;
    var compareAndBranch = this.PrefetchBound ? 6 : 3 + this.BranchMispredictPenalty;
    var shiftCost = shift == 0 ? 0 : this.Tier == CpuTier.I8086 ? 4 + 4 * shift : 2;
    var scan = (keyCount / 2) * (load + arithmetic + compareAndBranch);
    var hash = 2 * load + arithmetic + compareAndBranch + shiftCost;
    return hash < scan;
  }

  /// <summary>O0106: maximum extra IR operations worth spending to remove a trace join.
  /// This is a conservative proxy for encoded size, not a byte estimate.</summary>
  public int MaxTraceDuplicationInstructions => this.Objective != CostObjective.Speed ? 0
    : this.PrefetchBound ? 2 : this.Tier < CpuTier.I80486 ? 4 : 6;

  /// <summary>Representative latency of a 16-bit <c>MUL</c>/<c>IMUL</c> on this core, in cycles. The early
  /// parts pay dearly (the 8086 microcodes it into three digits), the 386 an order of magnitude less, the P6
  /// a few - which is exactly why replacing a multiply by shift/add (O0078) is a large win on an 8086 and a
  /// wash on a P6.</summary>
  public int Mul16Cycles => this.Tier switch {
    CpuTier.I8086 => 124,
    CpuTier.I80286 => 21,
    CpuTier.I80386 => 12,
    CpuTier.I80486 => 15,
    CpuTier.Pentium => 11,
    _ => 4,
  };

  /// <summary>Representative latency of a 16-bit <c>DIV</c>/<c>IDIV</c> on this core, in cycles. Never cheap,
  /// and the divide-by-constant reciprocal rewrite (O0056) pays back on every tier.</summary>
  public int Div16Cycles => this.Tier switch {
    CpuTier.I8086 => 154,
    CpuTier.I80286 => 22,
    CpuTier.I80386 => 27,
    CpuTier.I80486 => 40,
    CpuTier.Pentium => 25,
    _ => 20,
  };

  /// <summary>
  /// Representative x87 multiply latency used by O0338. The early entries model an 8087/80287/80387
  /// attached to the corresponding integer core; the later entries model the integrated 486/Pentium/P6
  /// FPUs. They are deliberately conservative register-operation figures: the cost model needs the
  /// generation ordering and the reciprocal break-even point, not a promise about one exact stepping.
  /// </summary>
  public int X87MultiplyCycles => this.Tier switch {
    CpuTier.I8086 => 145,
    CpuTier.I80286 => 145,
    CpuTier.I80386 => 57,
    CpuTier.I80486 => 16,
    CpuTier.Pentium => 3,
    _ => 4,
  };

  /// <summary>
  /// Representative x87 divide latency paired with <see cref="X87MultiplyCycles"/>. FDIV remains much
  /// slower than FMUL across the supported generations, but on the discrete early coprocessors one
  /// reciprocal plus two multiplies still loses; that is why O0338 cannot use one global threshold.
  /// </summary>
  public int X87DivideCycles => this.Tier switch {
    CpuTier.I8086 => 203,
    CpuTier.I80286 => 203,
    CpuTier.I80386 => 91,
    CpuTier.I80486 => 73,
    CpuTier.Pentium => 39,
    _ => 39,
  };

  /// <summary>Representative x87 real memory load, excluding the scalar address/access charge.</summary>
  public int X87RealLoadCycles => this.Tier switch {
    <= CpuTier.I80286 => 55, CpuTier.I80386 => 35, CpuTier.I80486 => 5, _ => 3,
  };

  /// <summary>Representative x87 real memory store, excluding the scalar address/access charge.</summary>
  public int X87RealStoreCycles => this.Tier switch {
    <= CpuTier.I80286 => 85, CpuTier.I80386 => 50, CpuTier.I80486 => 8, _ => 3,
  };

  /// <summary>Representative FILD conversion cost across operand sizes.</summary>
  public int X87IntegerLoadCycles => this.Tier switch {
    <= CpuTier.I80286 => 55, CpuTier.I80386 => 60, CpuTier.I80486 => 15, CpuTier.Pentium => 3, _ => 5,
  };

  /// <summary>Representative FIST/FISTP conversion cost across operand sizes.</summary>
  public int X87IntegerStoreCycles => this.Tier switch {
    <= CpuTier.I80286 => 90, CpuTier.I80386 => 90, CpuTier.I80486 => 32, CpuTier.Pentium => 6, _ => 5,
  };

  /// <summary>Representative FADD/FSUB latency, with the same serial convention as multiply.</summary>
  public int X87AddCycles => this.Tier switch {
    <= CpuTier.I80286 => 95, CpuTier.I80386 => 35, CpuTier.I80486 => 15, _ => 3,
  };

  /// <summary>Representative compare latency (FCOM/FCOMP/FCOMPP).</summary>
  public int X87CompareCycles => this.Tier switch {
    <= CpuTier.I80286 => 55, CpuTier.I80386 => 26, CpuTier.I80486 => 5, _ => 4,
  };

  /// <summary>Representative x87 stack transfer or simple control operation.</summary>
  public int X87StackCycles => this.Tier switch {
    <= CpuTier.I80286 => 20, CpuTier.I80386 => 18, CpuTier.I80486 => 4, _ => 2,
  };

  /// <summary>Serial FWAIT overhead, without counting outstanding arithmetic a second time.</summary>
  public int X87WaitCycles => this.Tier switch {
    CpuTier.I8086 => 4, CpuTier.I80286 => 3, CpuTier.I80386 => 6, _ => 2,
  };

  /// <summary>Representative cost of a shift/add pair, the currency multiply decomposition trades a
  /// <c>MUL</c> for. Two cycles on everything from the 386 up; the 8086's barrel-less shifter makes even this
  /// several cycles, but still an order below its multiply.</summary>
  public int ShiftAddCycles => this.Tier <= CpuTier.I80286 ? 4 : 2;

  /// <summary>Representative scalar ALU cost in the serial estimate; a shift/add pair uses two.</summary>
  public int ScalarAluCycles => this.ShiftAddCycles / 2;

  /// <summary>Additional serial cost per scalar memory access; no cache misses or alignment assumed.</summary>
  public int ScalarMemoryAccessCycles => this.PrefetchBound ? 8 : this.Tier == CpuTier.I80386 ? 4 : 2;

  /// <summary>Representative taken transfer cost in the serial estimate (no dynamic prediction).</summary>
  public int TakenTransferCycles => this.Tier switch {
    CpuTier.I8086 => 16,
    CpuTier.I80286 or CpuTier.I80386 => 7,
    CpuTier.I80486 => 3,
    _ => 1,
  };

  /// <summary>The historical population-count approximation for O0078. Retained for callers
  /// that price chains in those units; new selection uses the actual instruction count below.</summary>
  public bool PreferShiftAddMultiply(int setBits) =>
    setBits >= 1 && 2L * setBits * this.ShiftAddCycles < this.Mul16Cycles;

  /// <summary>
  /// O0078: price every emitted register instruction, including initialization and carry-linked
  /// word-pair operations, conservatively at one shift/add-pair unit. Only SPEED trades code
  /// size for cycles. Comparing to a word multiply also conservatively bounds LONG chains,
  /// which otherwise need the wider runtime helper. A tie keeps the existing multiply.
  /// </summary>
  public bool PreferConstantMultiplyChain(int instructionCount) =>
    this.Objective == CostObjective.Speed && instructionCount > 0
    && (long)instructionCount * this.ShiftAddCycles < this.Mul16Cycles;

  /// <summary>
  /// O0271 indirect-call promotion profitability. The current per-target model intentionally preserves
  /// the established 30% threshold while moving ownership of that policy out of the transform. This is
  /// the extension point for future tier/objective-specific branch/code-growth pricing.
  /// </summary>
  public bool PreferIndirectCallPromotion(ulong targetCount, ulong totalCount)
    => IrDefaultCallCostModel.Instance.PreferIndirectCallPromotion(targetCount, totalCount);

  /// <summary>Price O0280 scalar arguments in native integer-width slots rather than raw field count.</summary>
  public bool PreferArgumentStructureReduction(IReadOnlyList<IrType> pieces) {
    ArgumentNullException.ThrowIfNull(pieces);
    var budget = this.Objective switch {
      CostObjective.Size => 2,
      CostObjective.Speed when this.Tier >= CpuTier.I80386 => 4,
      _ => 3,
    };
    return pieces.Count > 0 && pieces.Sum(piece =>
      Math.Max(1L, ((long)piece.Bits + this.MemoryScalarBits - 1) / this.MemoryScalarBits)) <= budget;
  }

  /// <summary>
  /// O0332: trade estimated removed body operations at the static call sites against table storage.
  /// Prefetch-bound targets price storage more heavily; these are heuristic units, not cycle timings.
  /// </summary>
  public bool PreferLookupTable(int bodyCost, int dynamicCallCount, int tableBytes) {
    if (this.Objective != CostObjective.Speed || bodyCost <= 0 || dynamicCallCount < 2 || tableBytes <= 0)
      return false;
    var bytesPerWorkUnit = this.PrefetchBound ? 8 : 32;
    var storageCost = ((long)tableBytes + bytesPerWorkUnit - 1) / bytesPerWorkUnit;
    return (long)bodyCost * dynamicCallCount > storageCost;
  }

  /// <summary>
  /// O0338's target-specific break-even: <c>N * FDIV</c> versus one reciprocal <c>FDIV</c> plus
  /// <c>N * FMUL</c>. Only SPEED asks to trade numerical reproducibility/code shape for cycles; strict
  /// exact-constant reciprocals never query this because their rewrite is semantics-preserving.
  /// </summary>
  public bool PreferReciprocalReuse(IrType type, int divisionCount) {
    if (this.Objective != CostObjective.Speed || divisionCount < 2 || !IsX87ArithmeticType(type))
      return false;
    return (long)divisionCount * this.X87DivideCycles
      > this.X87DivideCycles + (long)divisionCount * this.X87MultiplyCycles;
  }

  /// <summary>
  /// O0338 when <c>1/d</c> already exists: no reciprocal-formation cost remains, so each replacement is
  /// simply one FDIV versus one FMUL. Keep the SPEED gate consistent with the general relaxed rewrite.
  /// </summary>
  public bool PreferExistingReciprocalUse(IrType type, int divisionCount)
    => this.Objective == CostObjective.Speed && divisionCount >= 1 && IsX87ArithmeticType(type)
       && this.X87MultiplyCycles < this.X87DivideCycles;

  /// <summary>O0333: compare static data savings and the target's estimated indexed-load latency.</summary>
  public bool PreferLookupTableFormula(int tableBytes, int loads, int operations, int multiplies, int casts) {
    // Conservatively charge six bytes per IR operation/cast, without crediting the deleted load.
    if (this.Objective == CostObjective.Size)
      return 6L * ((long)loads * operations + casts) < tableBytes;
    if (operations <= 1 && multiplies == 0)
      return casts <= loads;
    var aluCycles = this.Tier <= CpuTier.I80286 ? 4 : 1;
    var loadCycles = this.Tier switch {
      <= CpuTier.I80286 => 16,
      <= CpuTier.Pentium => 5,
      _ => 8,
    };
    var cycles = (long)(operations - multiplies) * aluCycles + (long)multiplies * this.Mul16Cycles;
    return cycles * loads + (long)casts * aluCycles <= (long)loadCycles * loads
      && 6L * ((long)loads * operations + casts) < tableBytes;
  }

  private static bool IsX87ArithmeticType(IrType type)
    => type is { Kind: IrTypeKind.Float, Format: IrFloatFormat.Ieee, Bits: 32 or 64 or 80 };

  /// <summary>
  /// Explicit microarchitecture tuning for rename-stage elimination of plain GPR copies (O0246).
  /// The ISA floor alone never establishes this capability, including the original P6.
  /// </summary>
  public bool HasRegisterMoveElimination { get; init; }

  /// <summary>
  /// Whether a distinct, same-width GPR MOV can avoid execution on this tuned target.
  /// Of the widths used by the x86-16 allocator, only dword copies qualify (Intel 248966-050,
  /// section 3.5.1.12). Elimination is opportunistic; the instruction still consumes front-end bytes.
  /// </summary>
  public bool CanEliminateRegisterMove(int bits) => this.HasRegisterMoveElimination && bits == 32;

  /// <summary>
  /// Relative allocation cost of a surviving plain GPR copy in 16-bit code: encoded bytes plus
  /// an objective-dependent execution premium. The weights are heuristic, not cycle counts.
  /// </summary>
  internal int RegisterMoveCost(int bits) {
    var bytes = bits == 32 ? 3 : 2;
    if (this.CanEliminateRegisterMove(bits))
      return bytes;
    return bytes + (this.Objective switch {
      CostObjective.Speed => 2,
      CostObjective.Balanced => 1,
      _ => 0,
    });
  }

  /// <summary>True when writing an 8-bit sub-register (packing two BYTE locals into <c>AL</c>/<c>AH</c>,
  /// O0058) is a net win: on the byte-starved early parts it saves real bytes and a full-width move, but on a
  /// P6 the partial-register write introduces a false dependency / merge stall that costs more than it saves.</summary>
  public bool SubRegisterPackingProfitable => this.Tier < CpuTier.P6;

  /// <summary>O0091: prefer one independent wider definition over staged partial writes on later
  /// speed targets. The Pentium saves staging instructions; the P6 also avoids register merges.</summary>
  public bool PreferIndependentByteExtension => this.Tier >= CpuTier.Pentium
    && this.Objective == CostObjective.Speed;

  /// <summary>Core-era feature proxy for macro-fusion (O0109). A numeric P6 floor alone is not enough.</summary>
  public bool MacroFusionMatters => this.Objective == CostObjective.Speed
    && (this._features & (RuntimeCpuFeatures.Ssse3 | RuntimeCpuFeatures.Sse42 | RuntimeCpuFeatures.Avx)) != 0;

  /// <summary>Conservative Intel Core / later compare-and-branch fusion policy.
  /// ISA features are tuning proxies, not guarantees of fusion on every CPU implementing them.</summary>
  public bool CanMacroFuse(bool isTest, bool hasMemory, bool hasImmediate, Condition condition) {
    if (!this.MacroFusionMatters || (hasMemory && hasImmediate) || (byte)condition > 15)
      return false;
    if (isTest || (byte)condition is >= 2 and <= 7)
      return true;
    return (byte)condition >= 12
      && (this._features & (RuntimeCpuFeatures.Sse42 | RuntimeCpuFeatures.Avx)) != 0;
  }

  /// <summary>Independent scalar arithmetic can overlap on Pentium and later SPEED targets.</summary>
  public bool PreferBalancedReductionTrees => this.Objective == CostObjective.Speed && this.Tier >= CpuTier.Pentium;
  /// <summary>O0120: only pipelined SPEED targets can amortize four independent scalar chains.</summary>
  public bool PreferMultipleAccumulators => this.Objective == CostObjective.Speed && this.Tier >= CpuTier.Pentium;

  /// <summary>True when a hot loop's top is worth NOP-padding to a 16-byte instruction-fetch boundary (O0104
  /// block placement / C2): a speed objective on a core with a cache line to align to. The early parts fetch
  /// too little ahead to benefit, and a size objective never pays bytes for it.</summary>
  public bool AlignHotLoops => this.Objective == CostObjective.Speed && this.Tier >= CpuTier.I80486;

  /// <summary>O0127: only pipeline-capable SPEED targets benefit from overlapping scalar loads.</summary>
  public bool InterleaveLoopLoads => this.Objective == CostObjective.Speed && this.Tier >= CpuTier.I80486;

  /// <summary>Whether a two-stage software pipeline is worth extra live values and code.</summary>
  public bool PreferSoftwarePipelining => this.Objective == CostObjective.Speed && this.Tier >= CpuTier.Pentium;

  /// <summary>O0378: physical instruction-cache line size when speed can trade bytes for fetches.</summary>
  public int CacheLineEntryBytes => !this.AlignHotLoops ? 0 : this.Tier == CpuTier.I80486 ? 16 : 32;

  /// <summary>Fetch granularity for profiled jump-only targets (O0398); one disables padding.</summary>
  public int BranchTargetAlignment => this.AlignHotLoops ? 16 : 1;

  /// <summary>
  /// Compare only legal, equivalent forms. Fetch-bound targets and SIZE price bytes first;
  /// later SPEED prices decoder demand and execution work first. Ties preserve the incumbent.
  /// </summary>
  internal bool PreferEncoding(EncodingFormCost candidate, EncodingFormCost incumbent) {
    if (this.Objective == CostObjective.Balanced)
      return false;
    if (this.Objective == CostObjective.Size || this.PrefetchBound)
      return candidate.Bytes < incumbent.Bytes;
    var candidateScore = (this.DecodePressure(candidate), candidate.MicroOps, candidate.Bytes);
    var incumbentScore = (this.DecodePressure(incumbent), incumbent.MicroOps, incumbent.Bytes);
    return candidateScore.CompareTo(incumbentScore) < 0;
  }

  private long DecodePressure(EncodingFormCost form) {
    // P6: one complex (up to four uops) decoder and two simple decoders. Pentium:
    // two simple issue slots but no pairing assumed for a complex operation.
    var simple = Math.Max(0, form.Instructions - form.ComplexInstructions);
    var slots = this.Tier == CpuTier.P6
      ? Math.Max(form.ComplexInstructions, (form.Instructions + this.DecodeWidth - 1) / this.DecodeWidth)
      : form.ComplexInstructions + (simple + this.DecodeWidth - 1) / this.DecodeWidth;
    var microOpWidth = this.Tier == CpuTier.P6 ? 6 : this.DecodeWidth;
    var decode = Math.Max(slots, (form.MicroOps + microOpWidth - 1) / microOpWidth);
    // P6 fetches aligned 16-byte chunks. Before final layout only a lower bound is knowable;
    // exact boundary placement belongs to the scheduler (O0245).
    if (this.Tier == CpuTier.P6)
      decode = Math.Max(decode, (form.Bytes + 15) / 16);
    return decode + form.SerialCycles;
  }

  /// <summary>INC/DEC is smaller, but keep the historical later-core SPEED carry-dependency policy.</summary>
  internal bool PreferIncDecEncoding => this.PreferEncoding(
    new(1, 1, 1, SerialCycles: 1), new(3, 1, 1));

  /// <summary>
  /// The supported historical cores do not provide general zero-cost integer move elimination.
  /// Price each surviving word-register copy as two bytes, one decoded instruction and one uop.
  /// </summary>
  internal bool PreferAccumulatorRegister(int bytesSaved, int movesForAccumulator, int movesForOther)
    => this.PreferEncoding(
      new(2L * movesForAccumulator, movesForAccumulator, movesForAccumulator),
      new(bytesSaved + 2L * movesForOther, movesForOther, movesForOther));

  /// <summary>True when the two-byte <c>LOOP</c> instruction is preferable to the <c>DEC CX</c>/<c>JNZ</c>
  /// pair. It is smaller everywhere, but from the 486 on it is microcoded and slower than the two simple ops,
  /// so only a size objective (or a fetch-bound early part) should still choose it there.</summary>
  public bool PreferLoopInstruction => this.Tier < CpuTier.I80486 || this.Objective == CostObjective.Size
    || (this.Objective == CostObjective.Speed && !this.PreferEncoding(
      new(3, 2, 2), new(2, 1, 5, ComplexInstructions: 1, SerialCycles: 2)));

  /// <summary>O0244 cost of XLAT plus zeroing AH versus zeroing AH, copying AX to a dead DI,
  /// and loading AL from DS:BX+DI. The expansion includes an address-generation stall on the
  /// in-order cores; on P6 the costs tie and the compact lookup wins.</summary>
  private (int Compact, int Expanded) XlatWork => this.Tier switch {
    <= CpuTier.I80386 => (1, 2),
    CpuTier.I80486 or CpuTier.Pentium => (5, 4),
    _ => (3, 3),
  };

  /// <summary>Whether to keep XLAT when its result must be zero-extended and DI is dead.</summary>
  public bool PreferXlatInstruction => this.PreferCompactEncoding(this.XlatWork);

  /// <summary>LEAVE is one byte instead of three, but does not reduce execution work on later cores.
  /// Only SIZE chooses it; the model conservatively treats the unmodelled 186 as the 8086 tier.</summary>
  public bool PreferLeaveInstruction => this.Tier >= CpuTier.I80286 && this.Objective == CostObjective.Size;

  /// <summary>Choose PUSHA/POPA for a balanced save region when the caller has certified that the
  /// additional stack slots are unobservable. SPEED retains the explicit live-register set.</summary>
  public bool PreferAllRegisterSave => this.Tier >= CpuTier.I80286 && this.Objective == CostObjective.Size;

  private bool PreferCompactEncoding((int Compact, int Expanded) work)
    => this.Objective != CostObjective.Speed || work.Compact <= work.Expanded;

  /// <summary>
  /// The central profitability question for O0094/O0108/O0248: should a short data-dependent branch whose
  /// arms are <paramref name="armInstrBytes"/> bytes of straight-line, side-effect-free code be replaced by
  /// branchless mask/`CMOV` arithmetic? Only when a real predictor exists to be defeated (so the saved
  /// misprediction pays for the always-executed second arm) and the arms are small enough that executing both
  /// is cheaper than a flush. A size objective always keeps the branch (branchless is never smaller here).
  /// </summary>
  public bool PreferBranchless(int armInstrBytes, bool sideEffectFree) {
    if (!sideEffectFree || this.Objective == CostObjective.Size)
      return false;
    if (this.NoBranchPredictor)
      return false; // a not-taken branch is nearly free; mask arithmetic is pure overhead
    // Both arms execute, so the mask form is worth it only when doubling the arm work stays under the
    // misprediction it removes. Roughly one cycle per instruction byte executed on the always-run arm.
    return armInstrBytes <= this.BranchMispredictPenalty;
  }

  /// <summary>
  /// O0334 static-search break-even. Fetch-bound targets keep small loops instead of expanding
  /// their code; later targets tolerate more dispatch machinery. Dense and collision-free word
  /// switches may use the selector's constant-time paths. The thresholds are heuristics, not
  /// measured timings; the selector still verifies each encoding.
  /// </summary>
  internal IrStaticSearchForm ChooseStaticSearch(long[] keys, int count, bool ordered, bool fixedRecord) {
    if (this.Objective != CostObjective.Speed || count < (this.PrefetchBound ? 8 : 4))
      return IrStaticSearchForm.Linear;
    var treeThreshold = this.PrefetchBound ? 12 : 8;
    if (fixedRecord)
      return count >= treeThreshold ? IrStaticSearchForm.Binary : IrStaticSearchForm.Linear;

    // The native word selector normalizes case patterns to signed words before pricing the span.
    var patterns = keys.Select(value => (long)unchecked((short)value)).ToArray();
    var span = patterns.Max() - patterns.Min() + 1;
    if (IrSwitchQueries.IsDenseDispatch(count, span)
        || count >= 8 && IrSwitchQueries.FindLowBitPerfectHashWidth(patterns) >= 0)
      return IrStaticSearchForm.Switch;
    if (count < treeThreshold)
      return IrStaticSearchForm.Linear;
    return ordered ? IrStaticSearchForm.Binary : IrStaticSearchForm.Switch;
  }

  /// <summary>The largest constant trip count a tiny FOR loop is worth *fully* unrolling (O7/O0129). A
  /// fetch-bound early part (≤386) keeps the conservative four copies - more instruction bytes throttle the
  /// prefetch queue that is its bottleneck; a 486 or later, with a real instruction cache, tolerates a wider
  /// unroll that deletes more of the per-iteration compare/branch. Only consulted under a speed objective (the
  /// unroller is speed-gated), so it is never a size regression.</summary>
  public int MaxFullUnrollTrips => this.Tier >= CpuTier.I80486 ? 8 : 4;

  /// <summary>O0124 square tile edge for the combined byte width of one iteration's accesses.
  /// Reserve at most a quarter of representative L1 capacity for the tile, leaving room
  /// for other data, code and cache conflicts. Earlier targets and non-speed objectives decline.</summary>
  public int LoopTileSize(int bytesPerPoint) {
    if (this.Tier < CpuTier.I80486 || this.Objective != CostObjective.Speed || bytesPerPoint <= 0)
      return 0;
    var budget = this.Tier >= CpuTier.P6 ? 4096 : 2048;
    var edge = 1;
    while ((long)edge * edge * 4 * bytesPerPoint <= budget)
      edge *= 2;
    return edge >= 2 ? edge : 0;
  }

  /// <summary>
  /// The loop-unroll factor O0129 should apply to a body of <paramref name="bodyInstrBytes"/> bytes with the
  /// given <paramref name="tripCount"/> (0 = unknown at compile time). A size objective never unrolls; a
  /// fetch-bound early part unrolls at most 2x (more bytes throttle the prefetch queue that is the bottleneck);
  /// out-of-order cores tolerate wider unrolling to expose parallelism, but never past a small byte budget or
  /// a known short trip count.
  /// </summary>
  public int UnrollFactor(int tripCount, int bodyInstrBytes) {
    if (this.Objective == CostObjective.Size || bodyInstrBytes <= 0)
      return 1;
    if (tripCount is > 0 and < 4)
      return 1; // too few iterations to amortise a tail
    var byTier = this.Tier switch {
      <= CpuTier.I80286 => 2,   // fetch-bound: a little unrolling, then bytes hurt
      <= CpuTier.I80486 => 4,
      _ => 8,                    // superscalar: expose more independent work
    };
    // Keep the unrolled body inside a reasonable instruction-fetch window.
    while (byTier > 1 && (long)byTier * bodyInstrBytes > 128)
      byTier /= 2;
    if (tripCount > 0)
      while (byTier > 1 && tripCount % byTier != 0)
        --byTier; // prefer a factor that divides the trip count so no remainder tail is needed
    return byTier < 1 ? 1 : byTier;
  }

  /// <summary>O0147: cheapest legal packed INTEGER width in bytes, or zero to keep the scalar loop.
  /// Prices whole vectors, scalar remainder, transition/setup and vector register footprint in relative units.
  /// The current packed kernels have a fixed small register working set; no spill estimate is needed.
  /// The full-width kernel finishes an unchecked remainder in one masked vector on AVX-512BW (O0254), and
  /// in one overlapping vector when <paramref name="overlapTail"/> says the storage allows it (O0255).</summary>
  public int ChoosePackedIntegerWidth(int tripCount, int maximumBytes, bool checkedLoop, bool overlapTail = false) {
    if (this.Objective != CostObjective.Speed || maximumBytes is not (8 or 16 or 32 or 64)
        || tripCount < (checkedLoop ? 32 : 8))
      return 0;

    var bestWidth = 0;
    var bestCost = long.MaxValue;
    // MMX is not implied by SSE2, and its x87 transition is avoidable on wider targets.
    for (var width = maximumBytes == 8 ? 8 : 16; width <= maximumBytes; width *= 2) {
      var lanes = width / 2;
      var vectors = tripCount / lanes;
      if (vectors < (checkedLoop ? 2 : 1))
        continue;
      var (setup, vectorCost) = width switch {
        8 => (4, 7),
        16 => (0, 7),
        32 => (5, 8),
        _ => (10, 10),
      };
      var remainder = tripCount % lanes;
      var tail = remainder * 5L;
      if (remainder != 0 && !checkedLoop && width == maximumBytes) {
        if (width == 64)
          tail = 5;            // one masked vector, priced like a single scalar element
        else if (overlapTail)
          tail = vectorCost;   // one more, overlapping full vector
      }
      var cost = setup + (long)vectors * vectorCost + tail;
      if (cost >= bestCost)
        continue;
      bestCost = cost;
      bestWidth = width;
    }
    return bestWidth;
  }

  // O0175: these are abstract resource slots, not literal physical port numbers.
  private const int _INTEGER = 1;
  private const int _SECOND_INTEGER = 2;
  private const int _LOAD_OR_BUS = 4;
  private const int _STORE = 8;
  private const int _X87 = 16;

  /// <summary>
  /// Estimates scheduling costs for an already legal instruction. Intel's early integer cores have
  /// a single execution stream and a memory bus; Pentium can pair simple integer work with U-pipe
  /// work; P6 has separate integer and memory resources. These coarse classes deliberately do not
  /// assert exact pairing legality, cache latency or micro-op decomposition.
  /// </summary>
  internal InstructionScheduleCost GetScheduleCost(ScheduleOperation operation, bool readsMemory, bool writesMemory) {
    var accesses = (readsMemory ? 1 : 0) + (writesMemory ? 1 : 0);
    var early = this.Tier < CpuTier.Pentium;
    var integerLatency = this.Tier <= CpuTier.I80286 ? 3 : 1;
    var memoryLatency = this.Tier switch {
      CpuTier.I8086 => 8,
      CpuTier.I80286 => 5,
      CpuTier.I80386 => 4,
      _ => 3,
    };
    var executionLatency = operation switch {
      ScheduleOperation.Multiply => this.Mul16Cycles,
      ScheduleOperation.X87 => early ? 8 : 4,
      ScheduleOperation.Address => this.Tier <= CpuTier.I80286 ? 5 : 1,
      _ => integerLatency,
    };
    var latency = accesses == 0 ? executionLatency
      : accesses * memoryLatency + (operation == ScheduleOperation.Integer ? 0 : executionLatency);
    var ports = operation switch {
      ScheduleOperation.X87 => early || this.Tier >= CpuTier.P6 ? _X87 : _INTEGER,
      ScheduleOperation.Multiply => _INTEGER,
      _ when accesses != 0 && early => _LOAD_OR_BUS,
      _ when accesses != 0 && this.Tier == CpuTier.Pentium => _INTEGER,
      _ when writesMemory => _STORE,
      _ when readsMemory => _LOAD_OR_BUS,
      _ when this.Tier >= CpuTier.Pentium => _INTEGER | _SECOND_INTEGER,
      _ => _INTEGER,
    };
    var occupancy = early ? (accesses == 0 ? executionLatency : latency)
      : operation == ScheduleOperation.Multiply && this.Tier == CpuTier.Pentium ? executionLatency
      : 1;
    // RMW consumes both memory-access slots; on early cores the bus is occupied for longer.
    // LEA also consumes address capacity but does not touch memory or create an alias dependency.
    var addressCycles = accesses != 0 ? accesses * (early ? memoryLatency : 1)
      : operation == ScheduleOperation.Address ? 1 : 0;
    return new(latency, ports, occupancy, addressCycles);
  }

  /// <summary>
  /// O0129 scalar partial-unroll policy. Only powers of two are legal for the fixed-width remainder
  /// mask. The live-value budget approximates the pressure of overlapping copies; expensive serial
  /// operations reduce the payoff of removing loop control. These are conservative estimates, not
  /// measured register allocation or cycle counts.
  /// </summary>
  public int PartialUnrollFactor(long tripCount, int bodyInstrBytes, int liveValues, int latencyCycles) {
    if (this.Objective != CostObjective.Speed || tripCount < 0 || liveValues < 0 || latencyCycles < 0
        || tripCount is > 0 and < 4 || latencyCycles > 128)
      return 1; // loop-control savings cannot justify copying an opaque call or very costly operation

    var factor = this.UnrollFactor(0, bodyInstrBytes);
    var pressureBudget = this.Tier switch {
      <= CpuTier.I80286 => 16,
      <= CpuTier.I80486 => 32,
      _ => 48,
    };
    while (factor > 1 && ((long)factor * liveValues > pressureBudget
                         || tripCount > 0 && factor > tripCount
                         || factor > 2 && latencyCycles > 32
                         || factor > 4 && latencyCycles > 8))
      factor /= 2;

    // Prefer a whole number of groups if a useful divisor exists; otherwise the prologue handles
    // the remainder. Odd trip counts need not lose partial unrolling altogether.
    if (tripCount > 0)
      for (var divisor = factor; divisor > 1; divisor /= 2)
        if (tripCount % divisor == 0)
          return divisor;
    return factor;
  }

  /// <summary>The cost model implied by a <c>$CPU</c> floor and an <c>$OPTIMIZE</c> objective. The four
  /// metastatement CPU spellings map to their tier; anything else is the 8086 default.</summary>
  public static TargetCost For(int cpuLevel, bool optimizeSpeed, bool optimizeSize)
    => For(new RuntimeTarget(cpuLevel, RuntimeCpuFeatures.None), optimizeSpeed, optimizeSize);

  /// <summary>Preserves the normalized ISA features needed by microarchitecture-sensitive queries.</summary>
  public static TargetCost For(RuntimeTarget target, bool optimizeSpeed, bool optimizeSize) {
    var tier = target.CpuLevel switch {
      >= 686 => CpuTier.P6,
      >= 586 => CpuTier.Pentium,
      >= 486 => CpuTier.I80486,
      >= 386 => CpuTier.I80386,
      >= 286 => CpuTier.I80286,
      _ => CpuTier.I8086,
    };
    var objective =
      optimizeSize ? CostObjective.Size :
      optimizeSpeed ? CostObjective.Speed :
      CostObjective.Balanced;
    return new TargetCost(tier, objective, target.Features);
  }
}

/// <summary>Relative cost of a candidate instruction sequence; not a cycle-accurate simulation.</summary>
internal readonly record struct EncodingFormCost(long Bytes, long Instructions, long MicroOps,
  long ComplexInstructions = 0, long SerialCycles = 0);
