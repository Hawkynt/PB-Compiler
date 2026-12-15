using System.Runtime.CompilerServices;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Access-specific memory proofs from a loop version's selecting edge.</summary>
public static class LoopVersioningMemoryFacts {

  // A guard is scoped to its exact loop shape. If a later rewrite changes the proof's
  // inputs, induction or edges, forget the facts rather than assuming it preserved them.
  internal sealed class Scope {
    private readonly IrCondBr _chooser;
    private readonly IrBasicBlock _entry;
    private readonly IrBasicBlock _fast;
    private readonly IrBasicBlock _body;
    private readonly Snapshot _proof;
    private readonly (IrBasicBlock Block, IrBasicBlock[] Predecessors, IrBasicBlock[] Successors)[] _edges;

    internal Scope(IrCondBr chooser, IEnumerable<IrBasicBlock> blocks) {
      this._chooser = chooser;
      this._entry = chooser.Parent!;
      this._fast = chooser.IfTrue;
      this._body = ((IrCondBr)this._fast.Terminator!).IfTrue;
      this._edges = blocks.Select(block => (block, block.Predecessors.ToArray(), block.Successors.ToArray())).ToArray();
      this._proof = new Snapshot([chooser, this._fast.Terminator!]);
    }

    internal bool IsValidAt(IrBasicBlock block, IrDominators? dominators)
      => !ReferenceEquals(block, this._fast)
         && this._edges.Any(edge => ReferenceEquals(edge.Block, block))
         && ReferenceEquals(this._entry.Terminator, this._chooser)
         && ReferenceEquals(this._chooser.IfTrue, this._fast)
         && dominators is { } dom
         && dom.EdgeDominates(this._entry, this._fast, block)
         && dom.EdgeDominates(this._fast, this._body, block)
         && this._proof.IsValid()
         && this._edges.All(edge => edge.Predecessors.SequenceEqual(edge.Block.Predecessors)
                                    && edge.Successors.SequenceEqual(edge.Block.Successors));
  }

  private sealed class Snapshot {
    private readonly Dictionary<IrInstruction, (IrBasicBlock? Parent, IrValue[] Operands, IrBasicBlock[]? Incoming)> _values =
      new(ReferenceEqualityComparer.Instance);

    public Snapshot(IEnumerable<IrValue> roots) {
      var pending = new Stack<IrValue>(roots);
      while (pending.TryPop(out var value)) {
        if (value is not IrInstruction instruction
            || !this._values.TryAdd(instruction,
              (instruction.Parent, instruction.Operands.ToArray(), (instruction as IrPhi)?.IncomingBlocks.ToArray())))
          continue;
        foreach (var operand in instruction.Operands)
          pending.Push(operand);
      }
    }

    public bool IsValid()
      => this._values.All(pair => pair.Key.Parent is not null && ReferenceEquals(pair.Key.Parent, pair.Value.Parent)
        && pair.Value.Operands.SequenceEqual(pair.Key.Operands)
        && (pair.Key is not IrPhi phi || pair.Value.Incoming!.SequenceEqual(phi.IncomingBlocks)));
  }

  private sealed record Facts(Scope Scope, IrBasicBlock Block, IrValue Pointer, IrType Type,
    int Alignment, int Group, Snapshot Address);

  private static readonly ConditionalWeakTable<IrInstruction, Facts> _facts = new();

  private static (IrValue Pointer, IrType Type)? Access(IrInstruction instruction) => instruction switch {
    IrLoad load => (load.Pointer, load.Type),
    IrStore store => (store.Pointer, store.Value.Type),
    _ => null,
  };

  private static Facts? ValidFacts(IrInstruction instruction, IrDominators? dominators) {
    if (!_facts.TryGetValue(instruction, out var facts)
        || instruction.Parent is not { } block
        || !ReferenceEquals(block, facts.Block)
        || Access(instruction) is not { } access
        || !ReferenceEquals(access.Pointer, facts.Pointer)
        || !access.Type.Equals(facts.Type)
        || !facts.Scope.IsValidAt(block, dominators)
        || !facts.Address.IsValid())
      return null;
    return facts;
  }

  /// <summary>The power-of-two byte alignment proved for this access; one means unknown.</summary>
  public static int AlignmentOf(IrInstruction instruction) {
    ArgumentNullException.ThrowIfNull(instruction);
    return instruction.Parent?.Parent is { } fn ? AlignmentOf(instruction, IrDominators.Build(fn)) : 1;
  }

  internal static int AlignmentOf(IrInstruction instruction, IrDominators? dominators)
    => ValidFacts(instruction, dominators)?.Alignment ?? 1;

  internal static int AlignmentAt(IrInstruction instruction, IrBasicBlock block, IrDominators? dominators)
    => ValidFacts(instruction, dominators) is { } facts && facts.Scope.IsValidAt(block, dominators)
      ? facts.Alignment : 1;

  /// <summary>The guard-local disjoint range group; zero means unknown.</summary>
  public static int NoAliasGroupOf(IrInstruction instruction) {
    ArgumentNullException.ThrowIfNull(instruction);
    return instruction.Parent?.Parent is { } fn
      ? ValidFacts(instruction, IrDominators.Build(fn))?.Group ?? 0 : 0;
  }

  internal static bool AreDisjoint(IrInstruction first, IrInstruction second, IrDominators? dominators) {
    if (ValidFacts(first, dominators) is not { Group: > 0 } left)
      return false;
    return ValidFacts(second, dominators) is { Group: > 0 } right
           && ReferenceEquals(left.Scope, right.Scope) && left.Group != right.Group;
  }

  internal static void Set(IrInstruction instruction, Scope scope, int group, int alignment) {
    if (Access(instruction) is not { } access)
      throw new ArgumentException("expected a memory access", nameof(instruction));
    _facts.Add(instruction, new(scope, instruction.Parent!, access.Pointer, access.Type, alignment, group,
      new Snapshot([access.Pointer])));
  }
}
