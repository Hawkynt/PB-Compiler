using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  // A record's physical layout is a property of the type, not of a single allocation.
  // Any instance outside the private fixed-storage subset vetoes the type before lowering.
  private static void PrepareRecordLayouts(SemanticModel model, IrModule module,
      IReadOnlySet<VariableSymbol> sharedStorage) {
    if (model.CompactableRecordTypes.Count == 0)
      return;

    // Raw addresses can bypass the IR use graph (e.g. VARSEG returns a segment without
    // necessarily materializing its argument). Treat these source operations as opaque.
    if (model.IntrinsicBindings.Values.Any(i =>
        i.Name.StartsWith("VARPTR", StringComparison.OrdinalIgnoreCase)
        || i.Name.StartsWith("PEEK", StringComparison.OrdinalIgnoreCase)
        || i.Name.Equals("VARSEG", StringComparison.OrdinalIgnoreCase)
        || i.Name.Equals("SIZEOF", StringComparison.OrdinalIgnoreCase)))
      return;

    var bodies = model.MainBody.Concat(model.ProcedureList.SelectMany(p => p.Body ?? []))
      .Concat(model.DesugaredStatements.Values);
    if (AstWalker.DescendantNodes(bodies).Any(n => n is InlineAsmStmt or DefSegStmt or CallPtrStmt or PtrDerefExpr
        or DimStmt { AtAddress: not null } || n is CommandStmt c && IsRawMemoryCommand(c.Keyword)))
      return;

    var symbols = model.ModuleVariables.Values.Concat(model.VariableBindings.Values)
      .Concat(model.RedimBindings.Values)
      .Concat(model.ProcedureList.SelectMany(p => p.Variables.Values.Concat(p.Parameters).Concat(p.Captures)))
      .Distinct().ToArray();
    foreach (var name in model.CompactableRecordTypes) {
      if (model.Udts.Values.Any(u => !u.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
          && u.Fields.Any(f => ContainsRecord(f.Type, name))))
        continue;
      if (model.ProcedureList.Any(p => ContainsRecord(p.ReturnType, name)))
        continue;
      if (symbols.Any(s => ContainsRecord(s.Type, name)
          && !IsPrivateRecord(s, name, sharedStorage, model, module.FlatArrayDescriptors)))
        continue;
      module.CompactableRecordTypes.Add(name);
    }
  }

  private static bool IsRawMemoryCommand(string keyword) =>
    keyword.StartsWith("POKE", StringComparison.OrdinalIgnoreCase)
    || keyword.Equals("BLOAD", StringComparison.OrdinalIgnoreCase)
    || keyword.Equals("BSAVE", StringComparison.OrdinalIgnoreCase)
    || keyword.Equals("INTERRUPT", StringComparison.OrdinalIgnoreCase)
    || keyword.Equals("INTERRUPTX", StringComparison.OrdinalIgnoreCase);

  private static bool IsPrivateRecord(VariableSymbol symbol, string name,
      IReadOnlySet<VariableSymbol> sharedStorage, SemanticModel model, bool flatLayout) {
    if (symbol.Storage is not (VariableStorage.Local or VariableStorage.Global or VariableStorage.Static)
        || symbol.Storage == VariableStorage.Static && !flatLayout
        || symbol.IsCaptured || symbol.IsShared || sharedStorage.Contains(symbol)
        || model.ResourceData.ContainsKey(symbol))
      return false;
    return symbol.Type switch {
      UdtType u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase),
      ArrayType { IsDynamic: false, Element: UdtType u } array => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
        && symbol.ArrayClass is ArrayClass.Default or ArrayClass.Static or ArrayClass.Stack
        && HasRepresentableArraySize(array),
      _ => false,
    };
  }

  private static bool HasRepresentableArraySize(ArrayType array) {
    long size = array.Element.Size;
    if (size <= 0 || array.StaticBounds is not { } bounds || bounds.Count != array.Rank)
      return false;
    foreach (var (lower, upper) in bounds) {
      var count = (long)upper - lower + 1;
      if (count <= 0 || size > int.MaxValue / count)
        return false;
      size *= count;
    }
    return true;
  }

  private static bool ContainsRecord(PbType? type, string name) => type switch {
    UdtType u => PointsInto(u, name, []),
    ArrayType a => ContainsRecord(a.Element, name),
    PointerType { Target: UdtType target } => PointsInto(target, name, []),
    PointerType p => ContainsRecord(p.Target, name),
    ProcPtrType p => ContainsRecord(p.ReturnType, name)
      || p.ParameterTypes.Any(t => ContainsRecord(t, name)),
    _ => false,
  };

  /// <summary>As <see cref="ContainsRecord"/> through a pointer, whose TYPE may point back at itself.</summary>
  private static bool PointsInto(UdtType target, string name, HashSet<string> seen)
    => target.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
      || seen.Add(target.Name.ToUpperInvariant()) && target.Fields.Any(f
        => f.Type is PointerType { Target: UdtType next } ? PointsInto(next, name, seen) : ContainsRecord(f.Type, name));

  private void RegisterRecordStorage(VariableSymbol symbol, IrValue storage) {
    if (this._module is null)
      return;
    var layout = symbol.Type switch {
      UdtType u => u,
      ArrayType { IsDynamic: false, Element: UdtType u } => u,
      _ => null,
    };
    if (layout is not null && this._module.CompactableRecordTypes.Contains(layout.Name))
      this._module.RecordStorage.Add(storage, (layout, symbol.Type is ArrayType));
  }
}
