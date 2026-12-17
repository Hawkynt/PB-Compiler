using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0267's finite expansion of the existing guarded runtime-unrolled kernel.</summary>
internal static class ModuloUnroll {
  public static bool TryApply(IReadOnlyList<IrBasicBlock> body, IrBasicBlock latch,
      IReadOnlyList<IrPhi> phis, IReadOnlyList<IReadOnlyList<IrBasicBlock>> copies, TargetCost? cost) {
    if (cost is not { Objective: CostObjective.Speed, Tier: >= CpuTier.Pentium } || copies.Count < 2)
      return false;
    var source = body.SelectMany(block => block.Instructions).Where(i => !i.IsTerminator).ToArray();
    // Word arithmetic here wraps; checks, loads, stores, floating point, calls and other effects
    // are not allowed to migrate across a logical iteration boundary.
    if (source.Length == 0 || source.Any(i => !IsSupported(i)))
      return false;

    var operations = source.Select(i => ModuloOperation.For(
      ((IrBinary)i).Op == IrBinaryOp.Mul ? ModuloResource.Multiply : ModuloResource.Integer, cost)).ToArray();
    var dependencies = GetDependencies(source, operations, phis, latch);
    if (dependencies is null)
      return false;
    var schedule = ModuloScheduler.TrySchedule(operations, dependencies, ModuloResourceModel.For(cost), 32);
    if (schedule is null)
      return false;

    var written = copies.SelectMany(copy => copy.SelectMany(block => block.Instructions)
      .Where(i => !i.IsTerminator)).ToArray();
    if (written.Length != source.Length * copies.Count || written.Any(i => !IsSupported(i)))
      return false;
    var order = Enumerable.Range(0, written.Length).OrderBy(index =>
      (long)(index / source.Length) * schedule.InitiationInterval
        + schedule.CycleOffsets[index % source.Length]).ThenBy(index => index).ToArray();
    if (!OverlapsIterations(order, source.Length))
      return false;
    var scheduled = order.Select(index => written[index]).ToArray();
    if (!IsValidOrder(scheduled))
      return false;

    var first = copies[0][0];
    foreach (var instruction in written)
      instruction.Parent!.Remove(instruction);
    foreach (var instruction in scheduled)
      first.InsertBefore(instruction, first.Terminator!);
    return true;
  }

  private static bool IsSupported(IrInstruction instruction)
    => instruction is IrBinary {
      Type: { IsInteger: true, Bits: 16 },
      Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor,
    };

  private static List<ModuloDependency>? GetDependencies(IrInstruction[] source,
      ModuloOperation[] operations, IReadOnlyList<IrPhi> phis, IrBasicBlock latch) {
    var indices = new Dictionary<IrValue, int>(ReferenceEqualityComparer.Instance);
    for (var index = 0; index < source.Length; ++index)
      indices.Add(source[index], index);
    var edges = new List<ModuloDependency>();
    for (var consumer = 0; consumer < source.Length; ++consumer)
      foreach (var operand in source[consumer].Operands) {
        if (indices.TryGetValue(operand, out var producer)) {
          edges.Add(new(producer, consumer, operations[producer].Latency, 0));
          continue;
        }
        if (operand is not IrPhi phi || !phis.Contains(phi))
          continue;
        // A chain of phi-to-phi copies needs more than a distance-one edge. Decline rather
        // than guess which earlier iteration supplied the value.
        if (phi.IncomingFrom(latch) is not { } incoming || !indices.TryGetValue(incoming, out producer))
          return null;
        edges.Add(new(producer, consumer, operations[producer].Latency, 1));
      }
    return edges;
  }

  private static bool OverlapsIterations(int[] order, int width) {
    var latest = 0;
    foreach (var index in order) {
      var iteration = index / width;
      if (iteration < latest)
        return true;
      latest = Math.Max(latest, iteration);
    }
    return false;
  }

  private static bool IsValidOrder(IrInstruction[] order) {
    var pending = new HashSet<IrValue>(order, ReferenceEqualityComparer.Instance);
    var live = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in order) {
      if (instruction.Operands.Any(pending.Contains))
        return false;
      pending.Remove(instruction);
    }
    // Count values with uses outside the group as live at its exit. A backward walk then
    // includes every internal SSA version and every nonconstant input through its last use.
    var group = new HashSet<IrInstruction>(order, ReferenceEqualityComparer.Instance);
    foreach (var instruction in order)
      if (instruction.Users.Any(user => !group.Contains(user)))
        live.Add(instruction);
    if (live.Count > 6)
      return false;
    for (var index = order.Length - 1; index >= 0; --index) {
      live.Remove(order[index]);
      foreach (var operand in order[index].Operands)
        if (operand is not IrConstant)
          live.Add(operand);
      if (live.Count > 6)
        return false;
    }
    return true;
  }
}
