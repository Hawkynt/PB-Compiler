namespace PowerBasic.Compiler.Ir;

/// <summary>
/// A maximal straight-line run of instructions ending in exactly one terminator.
/// Phis (if any) lead the block; the terminator closes it. Predecessors are derived
/// from the terminators of sibling blocks so CFG edges never drift out of sync: the owning
/// function caches the derived map and drops it whenever a terminator, a block's last
/// instruction or the block list changes.
/// </summary>
public sealed class IrBasicBlock : IrValue {

  private readonly List<IrInstruction> _instructions = [];

  public IrBasicBlock(string label) : base(IrType.Void) => this.Label = label;

  /// <summary>A label for printing / referencing the block.</summary>
  public string Label { get; set; }

  /// <summary>Source-empty loop provenance: optimizers must not erase the wait or unroll its iterations.</summary>
  public bool IsSourceEmptyLoopHeader { get; set; }

  /// <summary>The function this block belongs to.</summary>
  public IrFunction? Parent { get; internal set; }

  /// <summary>
  /// The stable, function-local identity used by profile data. It is assigned when the block first
  /// joins a function and is deliberately independent of its current list position, so later block
  /// insertion, removal and layout changes do not renumber surviving profile sites.
  /// </summary>
  public int? ProfileId { get; internal set; }

  /// <summary>The instructions of this block in execution order.</summary>
  public IReadOnlyList<IrInstruction> Instructions => this._instructions;

  /// <summary>The leading phi instructions of this block.</summary>
  public IEnumerable<IrPhi> Phis => this._instructions.TakeWhile(i => i is IrPhi).Cast<IrPhi>();

  /// <summary>The closing terminator, or null while the block is still being built.</summary>
  public IrInstruction? Terminator =>
    this._instructions.Count > 0 && this._instructions[^1].IsTerminator ? this._instructions[^1] : null;

  /// <summary>The successor blocks per the terminator (empty if not yet terminated).</summary>
  public IEnumerable<IrBasicBlock> Successors => this.Terminator?.Successors ?? [];

  /// <summary>
  /// The blocks that branch to this one (derived from sibling terminators), each once, in function
  /// block order. The sequence is re-read from the current CFG every time it is enumerated.
  /// </summary>
  public IEnumerable<IrBasicBlock> Predecessors =>
    this.Parent is { } function ? EnumeratePredecessors(function, this) : [];

  private static IEnumerable<IrBasicBlock> EnumeratePredecessors(IrFunction function, IrBasicBlock block) {
    // The cached list is replaced, never mutated, so editing the CFG mid-enumeration is safe.
    foreach (var predecessor in function.PredecessorsOf(block))
      yield return predecessor;
  }

  /// <summary>Appends an instruction, claiming ownership.</summary>
  public T Append<T>(T instruction) where T : IrInstruction {
    instruction.Parent = this;
    this._instructions.Add(instruction);
    this.Parent?.InvalidateCfg();
    return instruction;
  }

  /// <summary>Inserts an instruction immediately before an existing one.</summary>
  public T InsertBefore<T>(T instruction, IrInstruction before) where T : IrInstruction {
    var at = this._instructions.IndexOf(before);
    if (at < 0)
      throw new ArgumentException("anchor instruction is not in this block", nameof(before));
    instruction.Parent = this;
    this._instructions.Insert(at, instruction);
    return instruction;
  }

  /// <summary>Inserts an instruction at a positional index (used to keep allocas at the block head).</summary>
  public T InsertAt<T>(int index, T instruction) where T : IrInstruction {
    instruction.Parent = this;
    var last = this.LastInstruction;
    this._instructions.Insert(index, instruction);
    this.NoteLastInstructionChange(last);
    return instruction;
  }

  /// <summary>Inserts a phi at the head of the block (phis must precede ordinary instructions).</summary>
  public IrPhi AppendPhi(IrPhi phi) {
    phi.Parent = this;
    var at = 0;
    while (at < this._instructions.Count && this._instructions[at] is IrPhi)
      ++at;
    var last = this.LastInstruction;
    this._instructions.Insert(at, phi);
    this.NoteLastInstructionChange(last);
    return phi;
  }

  /// <summary>Detaches an instruction from this block (does not drop its operand uses).</summary>
  public void Remove(IrInstruction instruction) {
    var last = this.LastInstruction;
    if (this._instructions.Remove(instruction))
      instruction.Parent = null;
    this.NoteLastInstructionChange(last);
  }

  private IrInstruction? LastInstruction => this._instructions.Count > 0 ? this._instructions[^1] : null;

  /// <summary>The terminator is the last instruction: a new last one may change the CFG.</summary>
  private void NoteLastInstructionChange(IrInstruction? previousLast) {
    if (!ReferenceEquals(previousLast, this.LastInstruction))
      this.Parent?.InvalidateCfg();
  }

  public override string ToString() => this.Label;
}
