using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private Linker? _semanticLinker;
  private bool _closedLto;
  private bool _closedLtoDenied;
  private readonly Dictionary<string, (Label Label, int Bytes)> _importedCells = new(StringComparer.Ordinal);

  private void PrepareClosedLink(IReadOnlyList<PbuFile> units, IReadOnlyList<PblFile> libraries) {
    if (this.PostLinkProfile is not null || this._linkTimeUnits.Count == 0)
      return;
    this._semanticLinker = new Linker();
    foreach (var unit in units)
      this._semanticLinker.AddUnit(unit);
    foreach (var library in libraries)
      this._semanticLinker.AddLibrary(library);
  }

  private bool CanCaptureCompleteUnit(IrModule module)
    => model.MetaStatements.All(meta => meta.Command is "COMPILE" or "OPTIMIZE" or "LINK" or "COMPAT")
       && model.ProcedureList.All(proc => IsClosedSignature(proc)
         && module.FindFunction(IrLowering.IrNameOf(proc)) is { } function
         && function.IsDeclaration == proc.IsExternal)
       && DosIrLink.CanCapture(module) && IrVerifier.Verify(module).Count == 0;

  private IrModule? TryClosedLink(IrModule main) {
    // O0405 sample capture/reordering needs the ordinary linked image and its unit layout
    if (this._closedLtoDenied || this.UsesDosSampleLink || this._semanticLinker is null || !DosIrLink.CanCloneMain(main)
        || !model.ProcedureList.All(IsClosedSignature))
      return null;

    // The same native resolver determines which archive members participate. The temporary
    // main describes symbols only; code and relocation addresses are deliberately irrelevant.
    var symbols = new PbuFile { Name = "MAIN" };
    foreach (var proc in model.ProcedureList) {
      var hash = PbuFile.HashSignature(SignatureOf(proc));
      if (!proc.IsExternal)
        symbols.Exports.Add(new(proc.Name, proc.IsFunction ? PbuExportKind.Function : PbuExportKind.Sub, hash, 0));
      else if (main.FindFunction(IrLowering.IrNameOf(proc)) is { HasNoUsers: false })
        symbols.Imports.Add(new(proc.Name, hash));
    }
    foreach (var name in RuntimeTrimmer.Instance.ProviderOf.Keys)
      symbols.Exports.Add(new(name, PbuExportKind.Sub, 0, 0));

    try {
      return this.MergeParticipatingUnits(main, this._semanticLinker.ResolveUnits(symbols).Skip(1));
    } catch (LinkException) {
      // The ordinary native linker is responsible for the final diagnostic.
      return null;
    } catch (IrLinkException) {
      return null;
    }
  }

  private IrModule? MergeParticipatingUnits(IrModule main, IEnumerable<PbuFile> participating) {
    var modules = new List<IrModule>();
    foreach (var unit in participating) {
      if (unit.Foreign || unit.Commons.Count != 0 || unit.LinkTimeIr.Length == 0
          || ReadSemanticSummary(unit) is not { } summary
          || summary.Dialect != main.Dialect || summary.EffectiveDialect != main.EffectiveDialect)
        return null;
      var exports = unit.Exports.Select(export => export.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
      if (exports.Count != unit.Exports.Count || !DosIrLink.PrepareUnit(summary, modules.Count, exports))
        return null;
      modules.Add(summary);
    }

    if (modules.Count == 0)
      return null;
    var merged = IrModuleLinker.Link(main, modules);
    return DosIrLink.IsClosed(merged) ? merged : null;
  }

  // Routing is speculative until every retained body has selected and allocated. No image bytes
  // have been emitted yet, so a failed speculation can retry the native path with the original IR.
  private void ValidateClosedRouting() {
    if (this._semanticLinker is null)
      return;
    try {
      _ = this.BackendMain();
      if (!this._closedLto || (this._backendMain is not null && this._backendDeclines.Count == 0))
        return;
    } catch (Exception exception) when (this._closedLto
        && exception is InvalidOperationException or NotSupportedException or ArgumentException) {
      // A speculative optimized graph can exceed the native backend's supported representation.
      // The unmodified native inputs are still available for the ordinary link.
    }

    this._closedLto = false;
    this._closedLtoDenied = true;
    this._backendProcs = null;
    this._backendMain = null;
    this._backendMainKnown = false;
    this._backendModule = null;
    this._backendRewrittenFrames = null;
    this._backendDeclines.Clear();
    this._earlierRoutingDeclines.Clear();
    this._backendDataOwnershipDenied = false;
    this._backendDynArrayOwnershipDenied = false;
    this._backendAbiRewriteDenied = false;
    this.ResetBackendGenerated();
    this.ResetBackendSemanticMerges();
  }

  private Mem? ResolveImportedCell(string name, bool materialize) {
    if (!this._closedLto || this._backendModule?.FindGlobal(name) is not { } global
        || !DosIrLink.IsImportedCell(global))
      return null;
    if (!materialize)
      return _ProbeCell;
    if (!this._importedCells.TryGetValue(name, out var cell)) {
      cell = (this._asm.DefineLabel(), DosIrLink.CellBytes(global));
      this._importedCells.Add(name, cell);
    }
    return Mem.At(cell.Label);
  }

  private void EmitImportedCells() {
    foreach (var (label, bytes) in this._importedCells.Values) {
      this._asm.Align(2);
      this._asm.MarkLabel(label);
      this._asm.Db(new byte[bytes]);
    }
  }

  private static bool IsClosedSignature(ProcedureSymbol proc)
    => proc.Alias is null && proc.OverloadIndex == 0 && !proc.IsNested
       && proc.CallConv == CallConvention.Basic && !proc.HasSretParam
       && !proc.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
       && !proc.Name.StartsWith("rt_", StringComparison.OrdinalIgnoreCase)
       && !proc.Name.StartsWith("thk_", StringComparison.OrdinalIgnoreCase)
       && (!proc.IsFunction || IsClosedReturn(proc.ReturnType))
       && proc.Parameters.All(parameter => !parameter.Seg && IsClosedParameter(parameter.Type));

  private static bool IsClosedReturn(PbType? type)
    => type is StringType or ScalarType { ByteSize: 1 or 2 or 4 }
       or ScalarType { IsFloat: true, ByteSize: 8 or 10 };

  private static bool IsClosedParameter(PbType type)
    => type is StringType or UdtType or ArrayType or ScalarType { ByteSize: 1 or 2 or 4 }
       or ScalarType { IsFloat: true, ByteSize: 8 };
}
