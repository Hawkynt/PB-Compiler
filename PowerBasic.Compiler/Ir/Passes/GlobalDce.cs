namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Module-level global dead-code elimination (LLVM's globaldce): removes functions and global
/// variables that nothing references. A function is dead when it has no users (no <c>call</c>, no
/// taken address) and is not the program entry <c>@main</c> - clearing a dead function's body drops
/// its callees' and globals' uses, so removal cascades to a fixpoint (a function that becomes
/// unreferenced once its only caller is deleted, e.g. after inlining, is then removed too). A global
/// variable is dead when it has no users. This shrinks the emitted module - dead code and dead data
/// that survived per-function DCE because they were only kept alive by other dead code.
/// The optional whole-program store sweep also removes writes to unobserved scalar source cells.
/// </summary>
public static class GlobalDce {

  /// <summary>Removes dead functions, globals and optionally stores; returns the number of removals.</summary>
  /// <param name="module">The module to sweep.</param>
  /// <param name="removeGlobals">
  /// Whether unreferenced global VARIABLES go too. The native DOS build lays its data out from the bound
  /// program, not the IR, and resolves IR globals by name - the DATA cursor, a dynamic array's
  /// descriptor cells - so deleting one there saves nothing and leaves a name it can no longer find.
  /// </param>
  /// <param name="removeDeadStores">
  /// Whether this consumer owns the source program's storage and may erase write-only source cells.
  /// </param>
  public static int Run(IrModule module, bool removeGlobals = true, bool removeDeadStores = false) {
    ArgumentNullException.ThrowIfNull(module);
    var removed = 0;
    var canRemoveStores = removeDeadStores && CanObserveAllSourceUses(module);

    // functions, to a fixpoint: deleting a dead function frees its callees, which may then be dead too
    for (var changed = true; changed;) {
      changed = false;
      var farTargets = FarEntryTargets(module);
      foreach (var function in module.Functions.ToList())
        if (function.HasNoUsers && !IsEntry(function) && !farTargets.Contains(function)) {
          function.ClearBody();               // drop the body's operand uses so callees/globals lose this user
          module.RemoveFunction(function);
          ++removed;
          changed = true;
        }

      if (canRemoveStores) {
        var stores = RemoveWriteOnlyStores(module);
        removed += stores;
        changed |= stores != 0;
      }
    }

    // Native emission needs metadata for special name-resolved cells, not for unused source scalars.
    // Hosted emission retains its ordinary unused-definition sweep.
    foreach (var global in module.Globals.ToList())
      if (global.HasNoUsers && (removeGlobals || canRemoveStores && IsPrivateScalar(global))) {
        module.RemoveGlobal(global);
        ++removed;
      }

    return removed;
  }

  // Inline assembly can address a source cell by name, and a partially lowered body can
  // observe it without an IR operand. Do not derive a whole-program proof in either case.
  private static bool CanObserveAllSourceUses(IrModule module)
    => module.ProcedureLoweringDeclines.Count == 0
      && !module.Functions.Any(function => function.HasInlineAsm || function.HasErrorHandler
        || function.AllInstructions.Any(instruction => instruction is IrInlineAsm)
        || (function.IsDeclaration && !function.Name.StartsWith("rt_", StringComparison.Ordinal)));

  private static int RemoveWriteOnlyStores(IrModule module) {
    var affected = new HashSet<IrFunction>();
    var removed = 0;
    foreach (var global in module.Globals) {
      if (!IsPrivateScalar(global) || global.HasNoUsers || !global.Users.All(user =>
          user is IrStore store && ReferenceEquals(store.Pointer, global)
          && !ReferenceEquals(store.Value, global) && !store.IsPackedMode13Write
          && store.Parent?.Parent is not null))
        continue;

      foreach (var store in global.Users.ToArray()) {
        affected.Add(store.Parent!.Parent!);
        store.EraseFromParent();
        ++removed;
      }
    }

    // Do not erase the RHS explicitly: ordinary DCE knows which producers may trap,
    // perform I/O or otherwise have observable effects. Dropping pure address producers
    // also frees procedure references before the next module iteration.
    foreach (var function in affected)
      removed += Dce.Run(function);
    return removed;
  }

  private static bool IsPrivateScalar(IrGlobalVariable global)
    => global.Count == 1 && global.IsZeroInitialized && !global.HasConstantInitializer
      && global.ValueType.Kind is IrTypeKind.Int or IrTypeKind.Float
      && (global.Name.StartsWith("g.", StringComparison.Ordinal)
        || global.Name.StartsWith("static.", StringComparison.Ordinal))
      // PBV cells alias native runtime data even when their source name starts with g.
      && !global.Name.StartsWith("g.pbv", StringComparison.OrdinalIgnoreCase);

  internal static bool IsEntry(IrFunction function) => function.Name.Equals("main", System.StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// The procedures a far entry thunk names. <see cref="IrFarEntry"/> carries its target as a property,
  /// not an operand, so the target has no recorded user - and a lambda reached only through a delegate
  /// looked unreferenced and was deleted, leaving the thunk jumping to a label nothing bound.
  /// </summary>
  internal static HashSet<IrFunction> FarEntryTargets(IrModule module)
    => module.Functions.Where(function => !function.IsDeclaration)
      .SelectMany(function => function.AllInstructions)
      .SelectMany(instruction => instruction.Operands)
      .OfType<IrFarEntry>()
      .Select(entry => entry.Target)
      .ToHashSet();
}
