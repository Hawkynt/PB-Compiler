using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private byte[] _unitLinkTimeIr = [];
  private IReadOnlyList<PbuFile> _linkTimeUnits = [];
  private HashSet<PbuFile> _linkTimeArchiveMembers = new(ReferenceEqualityComparer.Instance);

  private void PrepareLinkTimeInputs(IReadOnlyList<PbuFile> units, IReadOnlyList<PblFile> libraries,
      IReadOnlyList<Emit.Omf.OmfLibrary> omfLibraries) {
    this._linkTimeUnits = [];
    this._semanticLinker = null;
    this._linkTimeArchiveMembers.Clear();
    var candidates = units.Concat(libraries.SelectMany(library => library.Units)).ToArray();
    // The binary linker is the authority on mixed-language resolution (including decorated names).
    if (!this.Optimize || this.PostLinkProfile is not null || omfLibraries.Count != 0
        || candidates.Any(unit => unit.Foreign))
      return;
    this._linkTimeUnits = candidates;
    this._linkTimeArchiveMembers = libraries.SelectMany(library => library.Units)
      .ToHashSet<PbuFile>(ReferenceEqualityComparer.Instance);
    this.PrepareClosedLink(units, libraries);
  }

  private void CaptureLinkTimeIr(IrModule module) {
    if (this.CanCaptureCompleteUnit(module)) {
      try {
        this._unitLinkTimeIr = IrUnitFile.Write(module);
        return;
      } catch (NotSupportedException) {
        // A unit must still be usable natively when an instruction has no persistence encoding.
      }
    }
    var names = model.ProcedureList.Where(proc => !proc.IsExternal && IsSemanticLeafSignature(proc))
      .Select(IrLowering.IrNameOf);
    this._unitLinkTimeIr = IrLinkTimeInlining.Capture(module, names);
  }

  private void ImportLinkTimeIr(IrModule module) {
    if (this._linkTimeUnits.Count == 0)
      return;
    var imports = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    var summaries = new Dictionary<PbuFile, IrModule?>(ReferenceEqualityComparer.Instance);
    foreach (var proc in model.ProcedureList.Where(proc => proc.IsExternal && IsSemanticLeafSignature(proc))) {
      if (module.FindFunction(IrLowering.IrNameOf(proc)) is not { IsDeclaration: true } declaration
          || this.FindSemanticProvider(proc) is not { } provider)
        continue;
      if (!summaries.TryGetValue(provider, out var summary))
        summaries[provider] = summary = ReadSemanticSummary(provider);
      if (summary is null || summary.EffectiveDialect != module.EffectiveDialect
          || summary.Dialect != module.Dialect)
        continue;
      // Complete snapshots still contain memory-form locals; derive a leaf summary for mixed links.
      if (summary.FindFunction("main") is not null) {
        var source = summary.Functions.FirstOrDefault(function => function.Name.Equals(declaration.Name,
          StringComparison.OrdinalIgnoreCase));
        if (source is null)
          continue;
        var bytes = IrLinkTimeInlining.Capture(summary, [source.Name]);
        if (bytes.Length == 0)
          continue;
        summary = IrUnitFile.Read(bytes);
      }
      var leaf = summary.Functions.FirstOrDefault(f => f.Name.Equals(declaration.Name,
        StringComparison.OrdinalIgnoreCase));
      if (leaf is not null && IrLinkTimeInlining.TryImport(declaration, leaf))
        imports.Add(declaration);
    }

    IrLinkTimeInlining.Inline(module, imports, this.OptimizeSpeed, this.OptimizeSize);
  }

  private PbuFile? FindSemanticProvider(ProcedureSymbol proc) {
    // Refuse ambiguity, even when the binary linker could resolve it by archive extraction order.
    // In particular, never hide a signature mismatch by removing the import that reports it.
    var providers = this._linkTimeUnits.SelectMany(unit => unit.Exports
        .Where(export => export.Name.Equals(proc.Name, StringComparison.OrdinalIgnoreCase)
          || export.Name.Equals("_" + proc.Name, StringComparison.OrdinalIgnoreCase))
        .Select(export => (Unit: unit, Export: export))).Take(2).ToArray();
    if (providers.Length != 1)
      return null;
    var (unit, export) = providers[0];
    if (unit.LinkTimeIr.Length == 0 || export.Kind != PbuExportKind.Function
        || !export.Name.Equals(proc.Name, StringComparison.OrdinalIgnoreCase)
        || export.SignatureHash != PbuFile.HashSignature(SignatureOf(proc)))
      return null;
    // Removing the last native call to an archive member must not suppress validation of other
    // imports or duplicate publics that selecting that member would have exposed.
    if (this._linkTimeArchiveMembers.Contains(unit) && (unit.Imports.Count != 0 || unit.Exports.Count != 1))
      return null;
    return unit;
  }

  private static IrModule? ReadSemanticSummary(PbuFile unit) {
    try {
      return IrUnitFile.Read(unit.LinkTimeIr);
    } catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException
        or IndexOutOfRangeException or InvalidOperationException or NotSupportedException) {
      // The optional optimizer input is unusable, but the native representation still links.
      return null;
    }
  }

  private static bool IsSemanticLeafSignature(ProcedureSymbol proc)
    => proc.IsFunction && !proc.NoInline && !proc.IsStatic && !proc.IsNested
       && proc.Alias is null && proc.OverloadIndex == 0 && proc.CallConv == CallConvention.Basic
       && !proc.Name.StartsWith("rt_", StringComparison.OrdinalIgnoreCase)
       && !proc.Name.StartsWith("thk_", StringComparison.OrdinalIgnoreCase)
       && IsLinkTimeScalar(proc.ReturnType)
       && proc.Parameters.All(p => p.ByVal && !p.Seg && IsLinkTimeScalar(p.Type));

  private static bool IsLinkTimeScalar(PbType? type)
    => type is ScalarType { IsFloat: false, ByteSize: <= 4 };
}
