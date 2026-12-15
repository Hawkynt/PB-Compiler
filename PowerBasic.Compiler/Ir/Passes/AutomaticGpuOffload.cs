using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0319 — guarded hosted offload of independent integer array chains.</summary>
public static class AutomaticGpuOffload {

  private const int _MINIMUM_TRIPS = 65536;
  private const int _MAX_OPERATIONS = 15;
  private const string _RUNTIME = "rt_gpu_try_chain";

  private sealed record Kernel(IrGlobalVariable First, IrGlobalVariable Second, IrGlobalVariable Output, long Program);

  /// <summary>Estimates whether device work plus launch and round-trip transfer costs less than CPU work.</summary>
  public static bool IsProfitable(long trips, int operations) {
    if (trips < _MINIMUM_TRIPS || operations is < 1 or > _MAX_OPERATIONS)
      return false;
    // In quarter nanoseconds: CPU = 4*operations*trips; device = operations*trips,
    // transfer = 6*trips (12 bytes at 8 GB/s), launch = 400000.
    return (Int128)3 * operations * trips > 400000 + (Int128)6 * trips;
  }

  /// <summary>Versions eligible loops, leaving the original loop as the no-device path.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (module.FindFunction(_RUNTIME) is not null)
      return 0; // Do not bind a source-declared symbol or version the same loops again.

    IrFunction? runtime = null;
    var changed = 0;
    foreach (var function in module.Functions.Where(fn => !fn.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (ParallelLoopVersioning.TryMatch(function, header) is not { } candidate
            || MatchKernel(function, candidate) is not { } kernel)
          continue;
        runtime ??= module.AddFunction(new IrFunction(_RUNTIME, IrType.I32, [
          new IrArgument(IrType.Ptr, 0, "first"),
          new IrArgument(IrType.Ptr, 1, "second"),
          new IrArgument(IrType.Ptr, 2, "output"),
          new IrArgument(IrType.I64, 3, "trips"),
          new IrArgument(IrType.I64, 4, "program"),
        ]));
        Apply(candidate.Loop, kernel, runtime);
        ++changed;
      }
    }
    return changed;
  }

  private static Kernel? MatchKernel(IrFunction function, ParallelLoopVersioning.Candidate candidate) {
    var loop = candidate.Loop;
    if (loop.Trips < _MINIMUM_TRIPS || candidate.Start.Value != 0 || candidate.Step.Value != 1
        || loop.Test.Users.Any(user => user.Parent is not { } parent || !loop.Region.Contains(parent))
        || IrLoopDependenceAnalysis.Analyze(function, loop.Header) is not {
          IsComplete: true, HasLoopCarriedDependence: false,
        } dependence)
      return null;

    var arrays = new Dictionary<IrInstruction, IrGlobalVariable>(ReferenceEqualityComparer.Instance);
    foreach (var access in dependence.Accesses) {
      if (IrLoopDependenceAnalysis.ContiguousGlobal(loop, access) is not { } global)
        return null;
      arrays.Add(access.Instruction, global);
    }
    var stores = arrays.Keys.OfType<IrStore>().ToList();
    if (stores.Count != 1)
      return null;
    var store = stores[0];
    var used = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) { store };
    var output = arrays[store];
    if (!TryEncode(store.Value, arrays, used, out var kernel, out var operations)
        || !IsProfitable(loop.Trips, operations)
        || ReferenceEquals(kernel.First, kernel.Second)
        || ReferenceEquals(output, kernel.First) || ReferenceEquals(output, kernel.Second))
      return null;

    // Every memory access must participate in the expression. Its address computation was
    // already proved affine and wrap-free by ContiguousGlobal.
    if (arrays.Keys.Any(access => !used.Contains(access)))
      return null;
    foreach (var access in dependence.Accesses)
      MarkAddress(access.Pointer, loop.Counter, used);
    if (candidate.Body.Instructions.Any(instruction =>
        !instruction.IsTerminator && !ReferenceEquals(instruction, candidate.Next) && !used.Contains(instruction)))
      return null;

    return new(kernel.First, kernel.Second, output, kernel.Program);
  }

  private static bool TryEncode(IrValue value, Dictionary<IrInstruction, IrGlobalVariable> arrays,
      HashSet<IrInstruction> used, out (IrGlobalVariable First, IrGlobalVariable Second, long Program) kernel,
      out int operations) {
    kernel = default;
    operations = 0;
    long program = 0;
    IrGlobalVariable? second = null;
    // Walk backward from the store, putting the last operation in the high bits.
    while (value is IrBinary binary) {
      var opcode = Opcode(binary.Op);
      if (!binary.Type.IsInteger || binary.Type.Bits != 32 || opcode == 0
          || ++operations > _MAX_OPERATIONS || binary.Rhs is not IrLoad right
          || !arrays.TryGetValue(right, out var root)
          || second is not null && !ReferenceEquals(root, second))
        return false;
      second = root;
      used.Add(binary);
      used.Add(right);
      program = (program << 3) | opcode;
      value = binary.Lhs;
    }
    if (second is null || value is not IrLoad first || !arrays.TryGetValue(first, out var source))
      return false;
    used.Add(first);
    kernel = (source, second, program);
    return true;
  }

  private static int Opcode(IrBinaryOp op) => op switch {
    IrBinaryOp.Add => 1,
    IrBinaryOp.Sub => 2,
    IrBinaryOp.Mul => 3,
    IrBinaryOp.And => 4,
    IrBinaryOp.Or => 5,
    IrBinaryOp.Xor => 6,
    _ => 0,
  };

  private static void MarkAddress(IrValue value, IrPhi counter, HashSet<IrInstruction> used) {
    if (ReferenceEquals(value, counter) || value is not IrInstruction instruction || !used.Add(instruction))
      return;
    foreach (var operand in instruction.Operands)
      MarkAddress(operand, counter, used);
  }

  private static void Apply(CountedLoop loop, Kernel kernel, IrFunction runtime) {
    var preheader = loop.Preheader;
    preheader.Terminator!.EraseFromParent();
    var call = preheader.Append(new IrCall(IrType.I32, runtime, [
      kernel.First, kernel.Second, kernel.Output,
      new IrConstantInt(IrType.I64, loop.Trips),
      new IrConstantInt(IrType.I64, kernel.Program),
    ]));
    var success = preheader.Append(new IrCmp(IrCmpPred.Ne, call, new IrConstantInt(IrType.I32, 0)));
    var completed = preheader.Parent!.CreateBlock(loop.Header.Label + ".gpu");
    preheader.Append(new IrCondBr(success, completed, loop.Header));
    completed.Append(new IrBr(loop.Exit));
  }
}
