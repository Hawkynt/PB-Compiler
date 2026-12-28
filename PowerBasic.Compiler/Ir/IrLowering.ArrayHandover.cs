using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// What a caller knows of a dynamic array after an error left the procedure it was handed to (#1003).
/// The procedure re-describes the array in the block the call passed, and the caller reads that block
/// back behind the call - which an error skips when a handler of the caller takes over. So a procedure
/// that arms a handler flags each such call while it runs, and wherever an error can land it reads the
/// blocks of the flagged calls back first. An array parameter passed on hands over the block it came
/// in, so no frame in between keeps a description of its own.
/// </summary>
public sealed partial class IrLowering {

  /// <summary>A call that handed dynamic arrays over, and the flag that is set while it runs.</summary>
  private readonly record struct ArrayHandover(IrValue Running, List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)> Arrays);

  /// <summary>An address an error handler or <c>EXIT FAR AT</c> armed, and the branch that keeps its block reachable, if any.</summary>
  private readonly record struct ArmedLanding(IrCall Arm, IrBasicBlock Target, IrCondBr? Edge);

  private readonly List<ArrayHandover> _arrayHandovers = [];
  private readonly List<ArmedLanding> _armedLandings = [];

  /// <summary>For each array the unwind record releases, the cell naming the block a running call holds it in, or null.</summary>
  private readonly Dictionary<VariableSymbol, IrValue> _handedArrays = new(ReferenceEqualityComparer.Instance);

  /// <summary>Whether an error or an <c>EXIT FAR</c> can land in this procedure.</summary>
  private bool _landsHere;

  /// <summary>Whether <c>ON ERROR RESUME NEXT</c> can land behind any statement of this procedure.</summary>
  private bool _landsBehindStatements;

  private void FindLandings(IReadOnlyList<HirStatement> body) {
    var statements = BoundSources(body).SelectMany(source => AstWalker.BlockPreOrder([source])).ToList();
    this._landsBehindStatements = statements.Any(s => s is OnErrorStmt { ResumeNext: true });
    this._landsHere = statements.Any(s => s is OnErrorStmt or TryStmt or HandlerArmStmt or ExitFarStmt { AtLabel: not null });
  }

  /// <summary>Emits a call that hands arrays over, flagged while it runs when an error can land here.</summary>
  private IrCall HandArraysOver(Func<IrCall> call, List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)> arrays) {
    void SetHanded(Func<IrValue, IrValue> block) {
      foreach (var array in arrays)
        if (this._handedArrays.TryGetValue(array.Symbol, out var handed))
          this._b.Store(block(array.Block), handed);
    }

    SetHanded(block => block);
    var result = this.FlagHandover(call, arrays);
    SetHanded(_ => new IrNullPtr());
    return result;
  }

  private IrCall FlagHandover(Func<IrCall> call, List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)> arrays) {
    if (arrays.Count == 0 || !this._landsHere)
      return call();
    var running = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = "arrays.out" });
    this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrConstantInt(IrType.I16, 0), running));
    this._arrayHandovers.Add(new(running, arrays));
    this._b.Store(new IrConstantInt(IrType.I16, 1), running);
    var result = call();
    this._b.Store(new IrConstantInt(IrType.I16, 0), running);
    return result;
  }

  /// <summary>Reads back what the calls recorded since <paramref name="first"/> handed over, if an error left them.</summary>
  private void RecoverArrays(int first) {
    foreach (var handover in this._arrayHandovers.Skip(first).ToList()) {
      var left = this.NewBlock("arrays.left");
      var next = this.NewBlock("arrays.next");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I16, handover.Running), new IrConstantInt(IrType.I16, 0)), left, next);
      this._b.Position(left);
      this._b.Store(new IrConstantInt(IrType.I16, 0), handover.Running);
      foreach (var (block, symbol, array) in handover.Arrays)
        this.ReadBackArrayDescriptor(block, symbol, array);
      this._b.Br(next);
      this._b.Position(next);
    }
  }

  /// <summary>Puts <see cref="RecoverArrays"/> in front of every armed landing, once all calls of the procedure are known.</summary>
  private void FinishArmedLandings() {
    if (this._arrayHandovers.Count == 0)
      return;
    foreach (var (arm, target, edge) in this._armedLandings) {
      var landing = this.NewBlock("landing");
      this._b.Position(landing);
      this.RecoverArrays(0);
      this._b.Br(target);
      arm.SetOperand(arm.ArgCount, new IrBlockAddress(landing));
      if (edge is not null)
        edge.IfTrue = landing;
    }
  }
}
