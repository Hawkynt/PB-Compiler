using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private IReadOnlySet<string>? _hotBackendFunctions;
  private readonly HashSet<string> _alignedBackendFunctions = new(StringComparer.Ordinal);

  internal IReadOnlyCollection<string> AlignedBackendFunctionsForTesting => this._alignedBackendFunctions;

  private void AlignBackendFunction(string name) {
    if (!this.Optimize || !this.Cost.AlignHotFunctions || this._backendModule is not { } module)
      return;

    this._hotBackendFunctions ??= SelectiveFunctionAlignment.FindHotFunctions(module);
    if (!this._hotBackendFunctions.Contains(name))
      return;

    this._asm.AlignCode(16);
    this._alignedBackendFunctions.Add(name);
  }
}
