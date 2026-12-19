namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The strongly connected components of a function's control-flow graph (<see cref="GraphComponents{T}"/>
/// over its blocks and everything they reach).
/// </summary>
internal sealed class IrCfgComponents {

  private readonly GraphComponents<IrBasicBlock> _components;

  private IrCfgComponents(IrFunction fn)
    => this._components = new(fn.Blocks, block => block.Successors, ReferenceEqualityComparer.Instance);

  /// <summary>Computes the components of every block of <paramref name="fn"/> and of all they reach.</summary>
  public static IrCfgComponents Of(IrFunction fn) => new(fn);

  /// <summary>Whether the graph at construction time had the block; false for a block made since.</summary>
  public bool Knows(IrBasicBlock block) => this._components.Knows(block);

  /// <summary>Whether each block reaches the other (a block always shares a component with itself).</summary>
  public bool SameComponent(IrBasicBlock a, IrBasicBlock b)
    => ReferenceEquals(a, b) || this._components.SameComponent(a, b);

  /// <summary>Whether a path of at least one edge leads from the block back to itself.</summary>
  public bool OnCycle(IrBasicBlock block) => this._components.OnCycle(block);
}
