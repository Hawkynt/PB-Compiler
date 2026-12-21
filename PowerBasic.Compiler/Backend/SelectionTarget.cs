namespace PowerBasic.Compiler.Backend;

/// <summary>
/// What the instruction selector is compiling for: the CPU generation it may assume and the
/// optimization objective it is trading against. Both are properties of the whole compilation rather
/// than of an individual function; the IR remains target-independent.
/// </summary>
/// <param name="Optimize">whether optimization is enabled</param>
/// <param name="OptimizeSpeed">whether speed is preferred</param>
/// <param name="OptimizeSize">whether size is preferred</param>
/// <param name="Cost">optional target instruction cost model</param>
/// <param name="HardwareX87">whether native x87 conditional moves are available rather than software emulation</param>
/// <param name="CpuLevel">normalized x86 generation: 86, 186, 286, 386, 486, 586 or 686</param>
/// <param name="TargetFamily">machine target family</param>
/// <param name="ReturnedConditions">shared private result convention, if the native caller owns the module</param>
public readonly record struct SelectionTarget(
  bool Optimize = false,
  bool OptimizeSpeed = false,
  bool OptimizeSize = false,
  CodeGen.TargetCost? Cost = null,
  int CpuLevel = 86,
  MachineTargetFamily TargetFamily = MachineTargetFamily.X86_16,
  bool HardwareX87 = true,
  IReadOnlyDictionary<PowerBasic.Compiler.Ir.IrFunction, PowerBasic.Compiler.Ir.IrCmpPred>? ReturnedConditions = null) {

  /// <summary>Codegen-proven ordinary word cells, keyed by IR name and sharing an identity when
  /// names resolve to the same storage. Null means no global alias proof is available.</summary>
  public IReadOnlyDictionary<string, int>? IndependentWordCells { get; init; }

  /// <summary>
  /// Whether a QUAD's add, subtract and multiply wrap modulo 2^64 (pb36) rather than run on the x87,
  /// whose FISTP stores the integer indefinite when the exact result leaves the QUAD range. The
  /// earlier dialects keep the x87 form byte for byte.
  /// </summary>
  public bool WrappingQuadArithmetic { get; init; }

  /// <summary>Whether SSE instructions are explicitly available, independent of the integer floor.</summary>
  public bool HasSse { get; init; }

  /// <summary>Optional current-CFG edge observations for O0368 cold CASE arm placement.</summary>
  public Ir.Profiling.IrProfile? CaseArmProfile { get; init; }

  /// <summary>Whether 80186 instructions may be selected.</summary>
  public bool Cpu186OrLater => this.CpuLevel >= 186;

  /// <summary>Whether 80286 instructions and semantics may be selected.</summary>
  public bool Cpu286OrLater => this.CpuLevel >= 286;

  /// <summary>Whether 80386 instructions and 32-bit general-purpose registers may be selected.</summary>
  public bool Cpu386OrLater => this.CpuLevel >= 386;

  /// <summary>Whether 80486 instructions may be selected.</summary>
  public bool Cpu486OrLater => this.CpuLevel >= 486;

  /// <summary>Whether Pentium/80586 instructions may be selected.</summary>
  public bool Cpu586OrLater => this.CpuLevel >= 586;

  /// <summary>Whether P6/80686 instructions may be selected.</summary>
  public bool Cpu686OrLater => this.CpuLevel >= 686;

  /// <summary>An 8086 with no optimization - what a hand-built test function is selected for.</summary>
  public static SelectionTarget Baseline { get; } = new();
}
