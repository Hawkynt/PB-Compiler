using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0282 - a private register calling convention for procedures the program owns completely. A
/// procedure every caller of which is a direct call in this module can take its leading word arguments
/// in <c>AX, DX, BX, CX</c> (the Watcom convention as compiled with <c>-fpc</c>, <see cref="IrCallConvention.WatcallFpc"/>; any further ones stay on the stack) instead of
/// pushing each and reading it back through <c>BP</c>: the caller already has most of them in
/// registers, and the callee wants them there.
///
/// <para>
/// What may change is decided on the IR, where the whole call graph is visible, and the definition
/// and every call site are respecified together - the back end reads both from here. A procedure
/// keeps its BASIC stack ABI when anything could reach it by another route: its address taken (a
/// far entry for a delegate, or any use that is not the callee of a direct call), an explicit
/// convention in its declaration, the module entry, a unit or linked object whose callers are not in
/// this module (<see cref="IrModule.OwnsProcedureAbi"/>), inline assembly anywhere (a text
/// <c>CALL</c> is a caller the IR cannot see), or an indirect call whose complete target set is not
/// known. A complete set only fences its possible targets. Word parameters use one register; a 32-bit
/// integer or SINGLE uses a legal pair, and a DOUBLE requires all four registers.
/// </para>
/// <para>
/// A SPEED trade: it removes pushes and frame reads, and on a callee that was a leaf it can remove
/// the frame, but the arguments are spilled to the frame anyway where the body wants them in memory.
/// </para>
/// </summary>
public static class PrivateCallingConvention {

  /// <summary>Respecifies every eligible procedure; the number changed.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!module.OwnsProcedureAbi)
      return 0;
    var bodies = module.Functions.Where(function => !function.IsDeclaration).ToList();
    if (bodies.Any(function => function.HasInlineAsm))
      return 0;
    var calls = bodies.SelectMany(function => function.AllInstructions).OfType<IrCall>().ToList();
    var analyses = new IrModuleAnalysisManager(module);
    var graph = analyses.Get(IrModuleAnalyses.CallGraph);
    var escaped = GlobalDce.FarEntryTargets(module);
    var indirectTargets = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    foreach (var call in calls.Where(call => call.Callee is not IrFunction)) {
      var targets = analyses.Get(IrModuleAnalyses.FunctionTargets).Resolve(call.Callee);
      if (!targets.IsComplete)
        return 0;
      indirectTargets.UnionWith(targets.Functions);
    }
    var changed = 0;
    foreach (var function in bodies) {
      if (!IsEligible(function) || !graph.IsFullyVisible(function) || escaped.Contains(function)
          || indirectTargets.Contains(function))
        continue;
      var sites = graph.DirectCallsTo(function);
      if (sites.Count == 0 || sites.Any(site => !SignatureMatches(function, site)))
        continue;
      if (!PrivateFarArguments.TryAnalyze(function, sites, out var farParameters))
        continue;
      function.PrivateFarParameters = farParameters.Count == 0 ? null : farParameters;
      function.PrivateResultWordOffsets = ReturnStructureReduction.RegisterResultWordOffsets(function, sites);
      var convention = SelectArgumentConvention(function);
      var predicate = function.HasErrorHandler || HasCallerCleanupOverflow(function, convention)
        ? null : ReturnedConditionConvention.Analyze(function, sites);
      if (convention == IrCallConvention.Basic && predicate is null && function.PrivateResultWordOffsets is null)
        continue;
      function.SpecializeConvention(convention);
      function.PrivateReturnCondition = predicate;
      if (function.PrivateFarParameters is not null || function.PrivateResultWordOffsets is not null)
        function.SignatureRewritten = true;
      foreach (var site in sites)
        site.SpecializeConvention(convention);
      ++changed;
    }
    return changed;
  }

  private static bool IsEligible(IrFunction function)
    => function.Convention == IrCallConvention.Basic
       && !GlobalDce.IsEntry(function)
       && !function.IsVarArgs
       && function.PrivateReturnCondition is null
       && function.PrivateResultWordOffsets is null
       && function.Parameters.All(parameter => IsWatcallValue(parameter.Type));

  // Compare the two supported private argument channels using weighted transfer operations.
  // Common computation, call/return, and parameter reads cancel; the estimate does not depend
  // on the eventual physical allocation. Keep the existing register preference on a tie.
  private static IrCallConvention SelectArgumentConvention(IrFunction function) {
    var widths = Enumerable.Range(0, function.PrivateAbiParameterCount)
      .Select(index => X86CallAbi.WatcallWordCount(function, index)).ToArray();
    var plan = X86CallAbi.PlanWatcallArguments(widths);
    var words = widths.Sum(width => width ?? 0);
    var registerWords = plan.RegisterArguments.Sum(argument => argument.WordRegisters.Count);
    // BASIC has no two-word explicit far parameter representation; the typed private ABI is
    // the only legal candidate when this proof succeeds (including its stack overflow path).
    if (function.PrivateFarParameters is not null)
      return IrCallConvention.WatcallFpc;
    if (registerWords == 0)
      return IrCallConvention.Basic;

    var stackCost = words * 2;
    var spills = plan.RegisterArguments.Any(argument => argument.WordRegisters.Count > 1)
      || function.HasErrorHandler || function.AllInstructions.Any(instruction => instruction is IrAlloca);
    var registerCost = (words - registerWords) * 2 + registerWords
      + (spills ? registerWords : 0) + (words > registerWords ? 1 : 0);
    return registerCost <= stackCost ? IrCallConvention.WatcallFpc : IrCallConvention.Basic;
  }

  private static bool HasCallerCleanupOverflow(IrFunction function, IrCallConvention convention)
    => convention == IrCallConvention.WatcallFpc
      && X86CallAbi.PlanWatcallArguments(Enumerable.Range(0, function.PrivateAbiParameterCount)
        .Select(index => X86CallAbi.WatcallWordCount(function, index)).ToArray()).FirstStackArgument
        < function.PrivateAbiParameterCount;

  private static bool IsWatcallValue(IrType type)
    => type is { IsInteger: true, Bits: 16 or 32 }
      || type is { IsPointer: true, AddressSpace: 0 }
      || type is { IsIeeeFloat: true, Bits: 32 or 64 };

  private static bool SignatureMatches(IrFunction function, IrCall site) {
    if (site.Convention != function.Convention || site.ArgCount != function.Parameters.Count
        || !site.Type.SameStorage(function.ReturnType))
      return false;

    for (var index = 0; index < function.Parameters.Count; ++index) {
      var actual = site.GetOperand(index + 1).Type;
      var formal = function.Parameters[index].Type;
      if (!actual.SameStorage(formal) || actual.AddressSpace != formal.AddressSpace)
        return false;
    }

    return true;
  }
}
