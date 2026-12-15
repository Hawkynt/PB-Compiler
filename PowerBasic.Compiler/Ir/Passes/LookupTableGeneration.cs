using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0332 — evaluates a sufficiently expensive pure function over a small proven input domain
/// and replaces repeated dynamic calls with indexed loads from a generated table. Evaluation is
/// bit-exact; floating operations must prove exactness at each declared precision.
/// </summary>
public static class LookupTableGeneration {

  private const int _MAX_DOMAIN = 256;
  private const int _MAX_PARAMETER_BITS = 16;
  private const int _MAX_EVAL_STEPS = 4096;
  private const int _MAX_EVAL_DEPTH = 64;

  private readonly record struct CallSite(IrFunction Caller, IrCall Call, IrValue Source, IrInstruction[]? InputExpression);

  private readonly record struct Domain(long Lo, long Hi, bool RawBytePatterns) {
    public int Count => this.RawBytePatterns ? _MAX_DOMAIN : checked((int)(this.Hi - this.Lo + 1));
  }

  /// <summary>Generates profitable integer lookup tables; returns the number of functions tabled.</summary>
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Generates tables using the specified target profitability policy.</summary>
  public static int Run(IrModule module, IIrCallCostModel? costModel) => Run(module, costModel, false);

  /// <summary>Generates typed floating tables as well when the backend supports them.</summary>
  public static int Run(IrModule module, IIrCallCostModel? costModel, bool allowFloating, bool roundedIeee = false, bool nativeX87 = false) {
    ArgumentNullException.ThrowIfNull(module);
    costModel ??= IrDefaultCallCostModel.Instance;
    if (nativeX87) {
      // Inline assembly and unknown calls may change the control word or observe x87 status.
      // No compile-time floating evaluation is justified in that environment.
      if (module.Functions.Any(function => function.HasInlineAsm
          || function.AllInstructions.OfType<IrCall>().Any(call => call.Callee is not IrFunction callee
            || callee.IsDeclaration && !callee.Name.StartsWith("rt_", StringComparison.Ordinal)))) {
        nativeX87 = false;
        allowFloating = false;
      } else
        allowFloating = true;
    }
    var generated = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList())
      if (TryGenerate(module, function, costModel, allowFloating, roundedIeee, nativeX87))
        ++generated;
    return generated;
  }

  private static bool TryGenerate(IrModule module, IrFunction function, IIrCallCostModel costModel, bool allowFloating, bool roundedIeee, bool nativeX87) {
    if (function.Parameters.Count != 1
        || !IsSupportedResult(function.ReturnType, allowFloating, roundedIeee || nativeX87)
        || !IrCompileTimeEvaluator.IsPureGraph(module, function, allowFloating, nativeX87))
      return false;

    var parameterType = function.Parameters[0].Type;
    if (!(IrCompileTimeEvaluator.SupportedInteger(parameterType) && parameterType.Bits <= _MAX_PARAMETER_BITS)
        && !(allowFloating && IrCompileTimeEvaluator.SupportedFloat(parameterType)))
      return false;

    if (!TryCallSites(module, function, allowFloating, out var dynamicCalls, out var sourceType))
      return false;

    if (!TryDomain(sourceType, dynamicCalls, out var domain)
        || !costModel.PreferLookupTable(BodyCost(function), dynamicCalls.Count,
          domain.Count * (function.ReturnType.Bits / 8)))
      return false;

    var expressions = dynamicCalls.Where(site => site.InputExpression is not null)
      .DistinctBy(site => site.Call.Args.Single(), ReferenceEqualityComparer.Instance).ToArray();
    if (expressions.Length > 64)
      return false;
    var results = new Int128[domain.Count];
    for (var index = 0; index < domain.Count; ++index) {
      Int128 input = domain.RawBytePatterns ? index : domain.Lo + index;
      if (expressions.Length > 0) {
        Int128? argument = null;
        foreach (var site in expressions) {
          if (!IrCompileTimeEvaluator.TryEvaluateFloatingInput(site.Source, site.InputExpression!, input,
                roundedIeee, nativeX87, out var evaluated) || argument is { } known && known != evaluated)
            return false;
          argument = evaluated;
        }
        input = argument!.Value;
      }
      var steps = _MAX_EVAL_STEPS;
      if (!IrCompileTimeEvaluator.TryEvaluateWide(function, [input], ref steps, 0, _MAX_EVAL_DEPTH, out var result, roundedIeee, nativeX87))
        return false;                                // includes a path that traps, loops too long, or leaves the pure subset
      results[index] = result;
    }

    var bytes = function.ReturnType.Bits == 8 ? results.Select(value => unchecked((byte)value)).ToArray() : null;
    var extended = function.ReturnType.IsFloat && function.ReturnType.Bits == 80
      ? results.Select(IrCompileTimeEvaluator.ExtendedBits).ToArray() : null;
    var floats = function.ReturnType.IsFloat && extended is null
      ? results.Select(value => BitConverter.Int64BitsToDouble(unchecked((long)value))).ToArray() : null;
    var integers = bytes is null && floats is null && extended is null
      ? results.Select(value => unchecked((long)value)).ToArray() : null;
    var name = TableName(function, sourceType, expressions.Length > 0, domain);
    var table = module.FindGlobal(name);
    if (table is null) {
      table = module.AddGlobal(new IrGlobalVariable(name, function.ReturnType) {
        Bytes = bytes,
        IntegerValues = integers,
        FloatingValues = floats,
        ExtendedValues = extended,
        Count = domain.Count,
        IsZeroInitialized = false,
      });
    } else if (!table.ValueType.SameStorage(function.ReturnType) || table.Count != domain.Count
               || table.IsZeroInitialized || !SameInitializer(table, bytes, integers, floats, extended))
      return false;                                  // never silently reuse a same-named object with a different layout/value

    foreach (var site in dynamicCalls) {
      var call = site.Call;
      var block = call.Parent;
      if (block is null)
        continue;
      var index = TableIndex(block, call, site.Source, sourceType, domain);
      var address = block.InsertBefore(new IrGep(table, index, function.ReturnType), call);
      var load = block.InsertBefore(new IrLoad(call.Type, address), call);
      call.ReplaceAllUsesWith(load);
      call.EraseFromParent();
    }
    return true;
  }

  private static bool IsSupportedResult(IrType type, bool allowFloating, bool roundedIeee)
    => type.IsInteger && type.Bits is 8 or 16 or 32 or 64
       || allowFloating && type.IsIeeeFloat && (type.Bits is 32 or 64 || roundedIeee && type.Bits == 80);

  private static bool SameInitializer(IrGlobalVariable table, byte[]? bytes, long[]? integers, double[]? floats, IrFloat80[]? extended) {
    if ((table.ExtendedValues is null) != (extended is null) || (table.Bytes is null) != (bytes is null) || (table.IntegerValues is null) != (integers is null)
        || (table.FloatingValues is null) != (floats is null))
      return false;
    return (extended is null || table.ExtendedValues!.SequenceEqual(extended))
      && (bytes is null || table.Bytes!.SequenceEqual(bytes))
      && (integers is null || table.IntegerValues!.SequenceEqual(integers))
      && (floats is null || table.FloatingValues!.Select(BitConverter.DoubleToInt64Bits)
        .SequenceEqual(floats.Select(BitConverter.DoubleToInt64Bits)));
  }

  private static bool TryCallSites(IrModule module, IrFunction function, bool allowFloating,
      out List<CallSite> sites, out IrType sourceType) {
    sites = [];
    var parameter = function.Parameters[0].Type;
    sourceType = parameter;
    foreach (var caller in module.Functions.Where(caller => !caller.IsDeclaration
        && !caller.HasErrorHandler && !caller.HasInlineAsm))
      foreach (var call in caller.AllInstructions.OfType<IrCall>()) {
        if (!ReferenceEquals(call.Callee, function)
            || !IrCompileTimeEvaluator.SupportedCall(call, function, allowFloating))
          continue;
        var argument = call.Args.Single();
        if (argument is IrConstant)
          continue;
        if (!parameter.IsFloat) {
          sites.Add(new CallSite(caller, call, argument, null));
          continue;
        }
        // A floating interval alone is not finite. Find the integer source of the actual
        // expression, then enumerate its bit-exact results at every eligible call site.
        if (!IrCompileTimeEvaluator.TryFloatingInput(argument, out var source, out var expression)
            || source.Type.Bits > _MAX_PARAMETER_BITS)
          return false;
        if (sites.Count == 0)
          sourceType = source.Type;
        else if (!sourceType.Equals(source.Type))
          return false;
        sites.Add(new CallSite(caller, call, source, expression));
      }
    return sites.Count >= 2;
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
      var argument = site.Source;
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

  private static string TableName(IrFunction function, IrType sourceType, bool floatingInput, Domain domain) {
    if (domain.RawBytePatterns && !floatingInput)
      return $".lut.{function.Name}";
    var startPattern = IrCompileTimeEvaluator.Unsigned(sourceType.Bits, domain.RawBytePatterns ? 0 : domain.Lo);
    var sign = sourceType.Bits == 1 || sourceType.Signed ? 's' : 'u';
    var conversion = floatingInput ? ".fp" : "";
    return $".lut.{function.Name}.{sign}{sourceType.Bits}.{startPattern:x}.{domain.Count}{conversion}";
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
