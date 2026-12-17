using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Backend.X86Native;

/// <summary>O0376: group mutually active natural-loop blocks, accepting only actual page-locality improvements.</summary>
internal sealed class InstructionTlbPlacement {

  private readonly List<IrLoopAnalysis.Loop> _loops = [];
  private readonly Dictionary<IrFunction, IReadOnlyList<IrBasicBlock>> _orders = [];

  public IReadOnlyDictionary<IrFunction, IReadOnlyList<IrBasicBlock>> Orders => this._orders;

  public static InstructionTlbPlacement Plan(IrModule module) {
    var result = new InstructionTlbPlacement();
    foreach (var function in module.Functions) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
          || function.AddressTakenBlocks().Count != 0)
        continue;
      var analysis = IrLoopAnalysis.Build(function, IrDominators.Build(function));
      result._loops.AddRange(analysis.Loops);
      var groups = new Dictionary<IrBasicBlock, IrLoopAnalysis.Loop>();
      // Overlapping non-nested natural loops do not admit an unambiguous packing.
      if (analysis.TopLevelLoops.Any(loop => loop.Blocks.Any(block => !groups.TryAdd(block, loop))))
        continue;

      var order = new List<IrBasicBlock>(function.Blocks.Count);
      var placed = new HashSet<IrLoopAnalysis.Loop>();
      foreach (var block in function.Blocks) {
        if (!groups.TryGetValue(block, out var loop))
          order.Add(block);
        else if (placed.Add(loop))
          order.AddRange(function.Blocks.Where(loop.Blocks.Contains));
      }
      if (order.Count > 0 && order[0] == function.Entry && !order.SequenceEqual(function.Blocks))
        result._orders.Add(function, order);
    }
    return result;
  }

  public bool IsImprovement(IReadOnlyDictionary<IrBasicBlock, (int Start, int End)> baseline,
      IReadOnlyDictionary<IrBasicBlock, (int Start, int End)> candidate, int textOffset) {
    var (pageSize, entries) = TargetCost.HostedInstructionTlb;
    var improved = false;
    foreach (var loop in this._loops) {
      var before = CountPages(loop.Blocks.Select(block => baseline[block]), textOffset, pageSize);
      var after = CountPages(loop.Blocks.Select(block => candidate[block]), textOffset, pageSize);
      var comparison = (Math.Max(0, after - entries), after).CompareTo((Math.Max(0, before - entries), before));
      if (comparison > 0)
        return false;
      improved |= comparison < 0;
    }
    return improved;
  }

  internal static int CountPages(IEnumerable<(int Start, int End)> ranges, int textOffset, int pageSize) {
    var pages = new HashSet<long>();
    foreach (var (start, end) in ranges) {
      if (end <= start)
        continue;
      var first = ((long)textOffset + start) / pageSize;
      var last = ((long)textOffset + end - 1) / pageSize;
      for (var page = first; page <= last; ++page)
        pages.Add(page);
    }
    return pages.Count;
  }
}
