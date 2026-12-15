using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0332 — evaluates a sufficiently expensive pure integer function over a small proven input domain
/// and replaces repeated dynamic calls with indexed loads from a generated integer table. Evaluation is
/// deliberately bit-exact and integer-only; floating tables wait for exact runtime FP semantics.
/// </summary>
public static class LookupTableGeneration {

  private const int _MAX_DOMAIN = 256;
  private const int _MAX_PARAMETER_BITS = 16;
  private const int _MAX_EVAL_STEPS = 4096;
  private const int _MAX_EVAL_DEPTH = 64;

  private readonly record struct CallSite(IrFunction Caller, IrCall Call);

  private readonly record struct Domain(long Lo, long Hi, bool RawBytePatterns) {
    public int Count => this.RawBytePatterns ? _MAX_DOMAIN : checked((int)(this.Hi - this.Lo + 1));
  }

  /// <summary>Generates profitable integer lookup tables; returns the number of functions tabled.</summary>
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Generates tables using the specified target profitability policy.</summary>
  public static int Run(IrModule module, IIrCallCostModel? costModel) {
    ArgumentNullException.ThrowIfNull(module);
    costModel ??= IrDefaultCallCostModel.Instance;
    var generated = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList())
      if (TryGenerate(module, function, costModel))
        ++generated;
    return generated;
  }

  private static bool TryGenerate(IrModule module, IrFunction function, IIrCallCostModel costModel) {
    if (function.Parameters.Count != 1
        || !IrCompileTimeEvaluator.SupportedInteger(function.Parameters[0].Type)
        || function.Parameters[0].Type.Bits > _MAX_PARAMETER_BITS
        || !function.ReturnType.IsInteger || function.ReturnType.Bits is not (8 or 16 or 32 or 64)
        || !IrCompileTimeEvaluator.IsPureGraph(module, function))
      return false;

    var calls = module.Functions
      .Where(caller => !caller.IsDeclaration && !caller.HasErrorHandler && !caller.HasInlineAsm)
      .SelectMany(caller => caller.AllInstructions.OfType<IrCall>()
        .Where(call => ReferenceEquals(call.Callee, function) && IrCompileTimeEvaluator.SupportedCall(call, function))
        .Select(call => new CallSite(caller, call)))
      .ToList();
    var dynamicCalls = calls.Where(site => site.Call.Args.Single() is not IrConstantInt).ToList();
    if (dynamicCalls.Count < 2)
      return false;                                  // static data has to replace repeated runtime work, not a literal call

    if (!TryDomain(function.Parameters[0].Type, dynamicCalls, out var domain)
        || !costModel.PreferLookupTable(BodyCost(function), dynamicCalls.Count,
          domain.Count * (function.ReturnType.Bits / 8)))
      return false;

    var results = new long[domain.Count];
    for (var index = 0; index < domain.Count; ++index) {
      var input = domain.RawBytePatterns ? index : domain.Lo + index;
      var steps = _MAX_EVAL_STEPS;
      if (!IrCompileTimeEvaluator.TryEvaluate(function, [input], ref steps, 0, _MAX_EVAL_DEPTH, out var result))
        return false;                                // includes a path that traps, loops too long, or leaves the pure subset
      results[index] = result;
    }

    var bytes = function.ReturnType.Bits == 8 ? results.Select(value => unchecked((byte)value)).ToArray() : null;
    var integers = bytes is null ? results : null;
    var name = TableName(function, domain);
    var table = module.FindGlobal(name);
    if (table is null) {
      table = module.AddGlobal(new IrGlobalVariable(name, function.ReturnType) {
        Bytes = bytes,
        IntegerValues = integers,
        Count = domain.Count,
        IsZeroInitialized = false,
      });
    } else if (!table.ValueType.SameStorage(function.ReturnType) || table.Count != domain.Count
               || table.IsZeroInitialized || table.FloatingValues is not null
               || (bytes is not null
                 ? table.IntegerValues is not null || table.Bytes is null || !table.Bytes.SequenceEqual(bytes)
                 : table.Bytes is not null || table.IntegerValues is null || !table.IntegerValues.SequenceEqual(integers!)))
      return false;                                  // never silently reuse a same-named object with a different layout/value

    foreach (var site in dynamicCalls) {
      var call = site.Call;
      var block = call.Parent;
      if (block is null)
        continue;
      var index = TableIndex(block, call, call.Args.Single(), function.Parameters[0].Type, domain);
      var address = block.InsertBefore(new IrGep(table, index, function.ReturnType), call);
      var load = block.InsertBefore(new IrLoad(call.Type, address), call);
      call.ReplaceAllUsesWith(load);
      call.EraseFromParent();
    }
    return true;
  }

  /// <summary>
  /// Finds one contiguous domain covering every dynamic call. Eight-bit parameters retain the old
  /// full-pattern fallback when a range cannot be interpreted consistently; wider parameters require
  /// an actual proof no larger than the table budget.
  /// </summary>
  private static bool TryDomain(IrType parameterType, IReadOnlyList<CallSite> calls, out Domain domain) {
    domain = default;
    var lo = long.MaxValue;
    var hi = long.MinValue;
    var analyses = new Dictionary<IrFunction, IrRangeAnalysis?>(ReferenceEqualityComparer.Instance);

    foreach (var site in calls) {
      var argument = site.Call.Args.Single();
      if (!argument.Type.SameStorage(parameterType) || argument.Type.Bits != parameterType.Bits)
        return false;

      // Same bits but a different signed interpretation can turn one mathematical interval into two
      // disjoint ranges. A complete byte-pattern table is still exact; a narrowed table is not.
      if (argument.Type.Bits > 1 && argument.Type.Signed != parameterType.Signed)
        return FullByteDomain(parameterType, out domain);

      if (site.Call.Parent is not { } block)
        return false;
      if (!analyses.TryGetValue(site.Caller, out var analysis)) {
        analysis = IrRangeAnalysis.Build(site.Caller);
        analyses[site.Caller] = analysis;
      }
      if (analysis is null)
        return FullByteDomain(parameterType, out domain);

      var range = analysis.RangeAt(argument, block);
      if (range.IsEmpty || range.IsTop)
        return FullByteDomain(parameterType, out domain);
      lo = Math.Min(lo, range.Lo);
      hi = Math.Max(hi, range.Hi);
    }

    var count = hi - lo + 1;
    if (count is <= 0 or > _MAX_DOMAIN)
      return FullByteDomain(parameterType, out domain);

    var whole = ValueRange.OfType(parameterType);
    domain = new Domain(lo, hi,
      parameterType.Bits == 8 && lo == whole.Lo && hi == whole.Hi);
    return true;
  }

  private static bool FullByteDomain(IrType parameterType, out Domain domain) {
    domain = default;
    if (parameterType.Bits != 8)
      return false;
    var whole = ValueRange.OfType(parameterType);
    domain = new Domain(whole.Lo, whole.Hi, RawBytePatterns: true);
    return true;
  }

  private static string TableName(IrFunction function, Domain domain) {
    var parameterType = function.Parameters[0].Type;
    if (domain.RawBytePatterns)
      return $".lut.{function.Name}";
    var startPattern = IrCompileTimeEvaluator.Unsigned(parameterType.Bits, domain.Lo);
    var sign = parameterType.Bits == 1 || parameterType.Signed ? 's' : 'u';
    return $".lut.{function.Name}.{sign}{parameterType.Bits}.{startPattern:x}.{domain.Count}";
  }

  private static IrValue TableIndex(IrBasicBlock block, IrCall call, IrValue argument,
      IrType parameterType, Domain domain) {
    if (domain.RawBytePatterns)
      return block.InsertBefore(new IrCast(IrCastOp.ZExt, argument, IrType.I16), call);

    IrValue index = argument;
    if (argument.Type.Bits < 16) {
      var op = argument.Type.Bits == 1 || !parameterType.Signed ? IrCastOp.ZExt : IrCastOp.SExt;
      index = block.InsertBefore(new IrCast(op, argument, IrType.I16), call);
    }
    if (domain.Lo != 0)
      index = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, index, new IrConstantInt(index.Type, domain.Lo)), call);
    return index;
  }

  private static int BodyCost(IrFunction function)
    => function.Blocks.Sum(block => block.Instructions.Count(instruction => !instruction.IsTerminator && instruction is not IrPhi));

}
