namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>Original IR identities; a newly created block or call is not a training site.</summary>
internal sealed class IrProfileSites {

  private readonly Dictionary<IrBasicBlock, IrProfileBlockKey> _blocks = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<(IrBasicBlock, IrBasicBlock), IrProfileEdgeKey> _edges = [];
  private readonly Dictionary<IrCall, IrProfileCallKey> _calls = new(ReferenceEqualityComparer.Instance);

  public static IrProfileSites Capture(IrModule module) {
    var sites = new IrProfileSites();
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration))
      foreach (var block in function.Blocks) {
        if (block.ProfileId is not { } id)
          continue;
        sites._blocks.Add(block, new(function.Name, id));
        foreach (var target in block.Successors)
          if (target.ProfileId is { } targetId)
            sites._edges.TryAdd((block, target), new(function.Name, id, targetId));
        var ordinal = 0;
        foreach (var call in block.Instructions.OfType<IrCall>()) {
          if (call.Callee is IrFunction callee)
            sites._calls.Add(call, new(function.Name, id, ordinal, callee.Name));
          ++ordinal;
        }
      }
    return sites;
  }

  public object? Block(IrBasicBlock block)
    => this._blocks.TryGetValue(block, out var key) && block.Parent?.Name == key.FunctionName ? key : null;

  public object? Edge(IrBasicBlock from, IrBasicBlock to)
    => this._edges.TryGetValue((from, to), out var key) && from.Parent?.Name == key.FunctionName
      && to.Parent?.Name == key.FunctionName ? key : null;

  public object? Call(IrCall call)
    => this._calls.TryGetValue(call, out var key) && call.Parent?.ProfileId == key.BlockId
      && call.Parent?.Parent?.Name == key.CallerName && call.Callee is IrFunction callee
      && callee.Name == key.CalleeName ? key : null;
}
