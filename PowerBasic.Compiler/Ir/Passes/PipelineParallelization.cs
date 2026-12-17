using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0315 — outlines independent integer load/transform/store stages for hosted pipelines.</summary>
public static class PipelineParallelization {

  private sealed record Stages(IrLoad Load, IrStore Store, HashSet<IrInstruction> Producer,
    HashSet<IrInstruction> Transformer, HashSet<IrInstruction> Consumer);

  /// <summary>Versions eligible counted loops; returns the number of pipelines outlined.</summary>
  public static int Run(IrModule module) => Run(module, null);

  internal static int Run(IrModule module, IReadOnlySet<IrFunction>? excludedFunctions) {
    ArgumentNullException.ThrowIfNull(module);
    var changed = 0;
    var ordinal = 0;
    foreach (var fn in module.Functions.Where(fn => !fn.IsDeclaration).ToList()) {
      if (fn.HasErrorHandler || fn.HasInlineAsm || excludedFunctions?.Contains(fn) == true)
        continue;
      foreach (var header in fn.Blocks.ToList()) {
        if (ParallelLoopVersioning.TryMatch(fn, header) is not { Reduction: null } candidate
            || MatchStages(fn, candidate) is not { } stages)
          continue;

        var produce = Outline(module, candidate, stages, 0, ref ordinal);
        var transform = Outline(module, candidate, stages, 1, ref ordinal);
        var consume = Outline(module, candidate, stages, 2, ref ordinal);
        ParallelLoopVersioning.Apply(candidate, ParallelLoopVersioning.GetOrCreateShouldRun(module),
          GetOrCreatePipeline(module), produce, transform, consume);
        ++changed;
      }
    }
    return changed;
  }

  private static Stages? MatchStages(IrFunction fn, ParallelLoopVersioning.Candidate candidate) {
    var loop = candidate.Loop;
    if (IrLoopDependenceAnalysis.Analyze(fn, loop.Header)
          is not { IsComplete: true, HasLoopCarriedDependence: false }
        || !IrLoopDependenceAnalysis.HasBoundedPipelineAccesses(fn, loop))
      return null;

    var body = candidate.Body.Instructions.Where(i => !i.IsTerminator && !ReferenceEquals(i, candidate.Next)).ToList();
    var loads = body.OfType<IrLoad>().ToList();
    var stores = body.OfType<IrStore>().ToList();
    if (loads.Count != 1 || stores.Count != 1)
      return null;
    var load = loads[0];
    var store = stores[0];
    if (!IsToken(load.Type) || !IsToken(store.Value.Type))
      return null;

    var producer = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    var transformer = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    var consumer = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    if (!Collect(load.Pointer, loop.Counter, true, producer)
        || !Collect(store.Value, load, false, transformer)
        || !Collect(store.Pointer, loop.Counter, true, consumer)
        || !transformer.Any(i => i.Operands.Any(operand => ReferenceEquals(operand, load))))
      return null;

    producer.Add(load);
    consumer.Add(store);
    if (body.Any(i => !producer.Contains(i) && !transformer.Contains(i) && !consumer.Contains(i)))
      return null;
    return new(load, store, producer, transformer, consumer);
  }

  private static bool IsToken(IrType type) => type.IsInteger && type.Bits is 8 or 16 or 32;

  // Stage inputs are either the induction value (address stages) or the preceding buffered value.
  // No other SSA captures or memory effects cross the stage boundary.
  private static bool Collect(IrValue value, IrValue input, bool address, HashSet<IrInstruction> result) {
    if (ReferenceEquals(value, input) || value is IrConstantInt || address && value is IrGlobalVariable)
      return true;
    if (value is not IrInstruction instruction)
      return false;
    if (result.Contains(instruction))
      return true;

    var allowed = instruction switch {
      IrGep => address,
      IrCast { Op: IrCastOp.Trunc or IrCastOp.SExt or IrCastOp.ZExt } cast
        => cast.Type.IsInteger && cast.Value.Type.IsInteger && (address || IsToken(cast.Type)),
      IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } binary
        => binary.Type.IsInteger && (address || IsToken(binary.Type)),
      IrBinary { Op: IrBinaryOp.Mul } binary => binary.Type.IsInteger
        && (address || IsToken(binary.Type) && binary.Type.Bits != 16),
      _ => false,
    };
    if (!allowed || instruction.Operands.Any(operand => !Collect(operand, input, address, result)))
      return false;
    result.Add(instruction);
    return true;
  }

  private static IrFunction Outline(IrModule module, ParallelLoopVersioning.Candidate candidate,
      Stages stages, int stage, ref int ordinal) {
    string name;
    do
      name = $"pb_pipeline_stage_{ordinal++}";
    while (module.FindFunction(name) is not null);

    var input = new IrArgument(IrType.I64, 0, stage == 1 ? "token" : "iteration");
    var token = new IrArgument(IrType.I64, 1, "token");
    var fn = module.AddFunction(new IrFunction(name, stage == 2 ? IrType.Void : IrType.I64,
      stage == 2 ? [input, token] : [input]) { NoInline = true });
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    if (stage == 1)
      values[stages.Load] = builder.Trunc(input, stages.Load.Type);
    else
      values[candidate.Loop.Counter] = builder.Trunc(input, candidate.Loop.Counter.Type);
    if (stage == 2)
      values[stages.Store.Value] = builder.Trunc(token, stages.Store.Value.Type);

    var selected = stage == 0 ? stages.Producer : stage == 1 ? stages.Transformer : stages.Consumer;
    IrCloner.CloneStraightLine(entry, candidate.Body.Instructions.Where(selected.Contains), values);
    if (stage == 2)
      builder.Ret();
    else {
      var output = values[stage == 0 ? stages.Load : stages.Store.Value];
      builder.Ret(builder.Cast(output.Type.Signed ? IrCastOp.SExt : IrCastOp.ZExt, output, IrType.I64));
    }
    return fn;
  }

  private static IrFunction GetOrCreatePipeline(IrModule module)
    => module.FindFunction("rt_parallel_pipeline") ?? module.AddFunction(new IrFunction(
      "rt_parallel_pipeline", IrType.Void, [
        new IrArgument(IrType.I64, 0, "first"),
        new IrArgument(IrType.I64, 1, "step"),
        new IrArgument(IrType.I64, 2, "trips"),
      ]) { IsVarArgs = true });
}
