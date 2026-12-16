using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Semantic import of independent integer leaves. The native object still owns its public ABI and
/// storage; a temporary definition exists only while the normal inliner substitutes eligible calls.
/// </summary>
internal static class IrLinkTimeInlining {

  public static byte[] Capture(IrModule module, IEnumerable<string> names) {
    var summary = new IrModule(module.Name, module.Dialect, module.EffectiveDialect);
    foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase)) {
      if (module.FindFunction(name) is not { } source || !IsIndependentLeaf(source))
        continue;
      var leaf = summary.AddFunction(new IrFunction(source.Name, source.ReturnType,
        source.Parameters.Select(p => new IrArgument(p.Type, p.Index, p.Name))) {
        Convention = IrCallConvention.Basic,
      });
      CloneBody(source, leaf);
      Mem2Reg.Run(leaf);
      if (!IsIndependentLeaf(leaf) || leaf.AllInstructions.Any(i => i is IrAlloca or IrLoad or IrStore)) {
        leaf.ClearBody();
        summary.RemoveFunction(leaf);
      }
    }

    return summary.Functions.Count == 0 ? [] : IrUnitFile.Write(summary);
  }

  public static bool TryImport(IrFunction declaration, IrFunction leaf) {
    if (!declaration.IsDeclaration || declaration.NoInline || declaration.IsVarArgs
        || declaration.Convention != IrCallConvention.Basic || !IsIndependentLeaf(leaf)
        || leaf.AllInstructions.Any(i => i is IrAlloca or IrLoad or IrStore)
        || !declaration.ReturnType.Equals(leaf.ReturnType)
        || !declaration.Parameters.Select(p => p.Type).SequenceEqual(leaf.Parameters.Select(p => p.Type)))
      return false;

    CloneBody(leaf, declaration);
    return true;
  }

  public static void Inline(IrModule module, IReadOnlySet<IrFunction> imports, bool speed, bool size) {
    if (imports.Count == 0)
      return;
    try {
      Inliner.RunSelected(module,
        call => call.Callee is IrFunction callee && imports.Contains(callee),
        optimizeForSpeed: speed, optimizeForSize: size);
    } finally {
      // Calls that the inliner's cost model refused still resolve to their original native exports.
      foreach (var declaration in imports)
        declaration.ClearBody();
    }
  }

  private static void CloneBody(IrFunction source, IrFunction destination) {
    var map = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < source.Parameters.Count; ++i)
      map.Add(source.Parameters[i], destination.Parameters[i]);
    IrCloner.Clone(destination, source.Blocks, map, labelPrefix: "");
  }

  private static bool IsIndependentLeaf(IrFunction function)
    => !function.IsDeclaration && !function.NoInline && !function.HasInlineAsm && !function.HasErrorHandler
       && !function.ReturnsClosure && !function.IsVarArgs && function.Convention == IrCallConvention.Basic
       && function.Blocks.Count == 1 && function.Entry!.Terminator is IrRet
       && IsScalar(function.ReturnType) && function.Parameters.All(p => IsScalar(p.Type))
       && function.AllInstructions.All(IsIndependentInstruction);

  private static bool IsScalar(IrType type) => type.IsInteger && type.Bits is >= 1 and <= 32;

  // PowerBASIC's integer expression may be promoted to x87 before the assignment narrows it.
  // Keep the source's exact intermediate and rounding cast, rather than inventing integer wrap.
  private static bool IsNumeric(IrType type)
    => IsScalar(type) || type is { IsIeeeFloat: true, Bits: 32 or 64 or 80 };

  private static bool IsIndependentInstruction(IrInstruction instruction) {
    if (!instruction.Operands.All(o => o is IrArgument or IrInstruction or IrConstantInt or IrConstantFloat))
      return false;
    return instruction switch {
      IrAlloca a => a.Count == 1 && a.EnvRole == ClosureEnvRole.None && IsNumeric(a.Allocated),
      IrLoad load => load.Pointer is IrAlloca && IsNumeric(load.Type),
      IrStore store => store.Pointer is IrAlloca && IsNumeric(store.Value.Type),
      IrBinary binary => IsNumeric(binary.Type) && binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub
        or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
        or IrBinaryOp.FAdd or IrBinaryOp.FSub or IrBinaryOp.FMul,
      IrFNeg neg => IsNumeric(neg.Type),
      IrCmp cmp => IsNumeric(cmp.Lhs.Type) && IsNumeric(cmp.Rhs.Type),
      IrCast cast => IsNumeric(cast.Type) && IsNumeric(cast.Value.Type),
      IrSelect select => IsNumeric(select.Type),
      IrRet ret => ret.HasValue && IsScalar(ret.Value!.Type),
      _ => false,
    };
  }
}
