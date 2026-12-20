using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0169: a target-local result convention for fully owned word predicates.</summary>
public static class ReturnedConditionPlan {

  /// <summary>Builds the shared caller/callee plan after the last IR rewrite.</summary>
  public static IReadOnlyDictionary<IrFunction, IrCmpPred> Build(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var result = new Dictionary<IrFunction, IrCmpPred>(ReferenceEqualityComparer.Instance);
    if (!module.OwnsProcedureAbi || module.Dialect != Dialect.Pb36)
      return result;
    var graph = IrCallGraph.Build(module);
    if (module.Functions.Any(function => function.HasInlineAsm || function.HasErrorHandler
          || graph.HasIndirectCallsFrom(function)))
      return result;
    var escaped = GlobalDce.FarEntryTargets(module);
    foreach (var function in module.Functions) {
      // O0282 may already have given this function its private flag-returning convention.
      if (function.IsDeclaration || function.ReturnsClosure || function.IsVarArgs
          || function.PrivateReturnCondition is not null
          || function.ReturnType is not { IsInteger: true, Bits: 16 }
          || !graph.IsFullyVisible(function) || escaped.Contains(function)
          || !PreservesCallFlags(function))
        continue;
      var sites = graph.DirectCallsTo(function);
      if (sites.Count == 0 || !sites.Any(call => BranchConsumer(call) is not null)
          || sites.Any(call => call.Convention != function.Convention))
        continue;
      if (ReturnPredicate(function) is { } predicate)
        result.Add(function, predicate);
    }
    return result;
  }

  private static bool PreservesCallFlags(IrFunction function)
    => function.Convention == IrCallConvention.Basic
       || function.Convention is IrCallConvention.Watcall or IrCallConvention.WatcallFpc
          && function.Parameters.Count <= 4
          && function.Parameters.All(parameter => parameter.Type is { IsInteger: true, Bits: 16 }
               || parameter.Type is { IsPointer: true, IsFarPointer: false });

  private static IrCmpPred? ReturnPredicate(IrFunction function) {
    IrCmpPred? predicate = null;
    foreach (var block in function.Blocks) {
      if (block.Terminator is IrUnreachable)
        return null;
      if (block.Terminator is not IrRet)
        continue;
      if (ReturnCompare(block) is not { } cmp
          || predicate is { } previous && previous != cmp.Pred)
        return null;
      predicate = cmp.Pred;
    }
    return predicate;
  }

  internal static IrCmp? ReturnCompare(IrBasicBlock block)
    => block.Instructions is [.., IrCmp { Users.Count: 1 } cmp,
         IrCast { Op: IrCastOp.SExt, Users.Count: 1, Type: { IsInteger: true, Bits: 16 } } cast, IrRet ret]
       && ReferenceEquals(cast.Value, cmp) && ReferenceEquals(ret.Value, cast)
       && cmp.Lhs.Type is { IsInteger: true, Bits: 16 }
       && cmp.Rhs.Type is { IsInteger: true, Bits: 16 }
       && cmp.Pred is IrCmpPred.Eq or IrCmpPred.Ne or IrCmpPred.Slt or IrCmpPred.Sle
         or IrCmpPred.Sgt or IrCmpPred.Sge or IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge
      ? cmp : null;

  internal static IrCmp? BranchConsumer(IrCall call)
    => call.Users.Count == 1
       && call.Parent?.Instructions is [.., IrCall producer,
         IrCmp { Users.Count: 1, Pred: IrCmpPred.Eq or IrCmpPred.Ne } cmp, IrCondBr branch]
       && ReferenceEquals(producer, call) && ReferenceEquals(branch.Condition, cmp)
       && (ReferenceEquals(cmp.Lhs, call) && cmp.Rhs is IrConstantInt { Value: 0 }
           || ReferenceEquals(cmp.Rhs, call) && cmp.Lhs is IrConstantInt { Value: 0 })
      ? cmp : null;
}
