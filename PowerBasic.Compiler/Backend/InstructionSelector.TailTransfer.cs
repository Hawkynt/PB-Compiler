using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  private static bool IsTailStackAbi(IrFunction function)
    => function.Convention is IrCallConvention.Basic or IrCallConvention.Pascal or IrCallConvention.Stdcall
       && X86CallAbi.TryDefinitionStackLayout(function, out _, out _);

  private static bool CanTailTransferFrom(IrFunction function)
    // a far procedure's return address is a far one, which the transfer does not move
    => function.Module is { FarProcedures: false } && !GlobalDce.IsEntry(function)
       && !function.HasErrorHandler && !function.HasInlineAsm && !function.ReturnsClosure
       && !function.IsVarArgs && IsTailStackAbi(function)
       && (function.ReturnType.IsVoid || function.ReturnType is { IsInteger: true, Bits: 16 or 32 })
       && !function.AllInstructions.Any(i => i is IrAlloca alloca && TailRecursion.Escapes(alloca)
         || i is IrCall { Callee: IrFunction callee } && NonLocalJumpIntrinsics.Contains(callee.Name));

  private static IrCall? FindTailTransfer(IrFunction caller, IrBasicBlock block) {
    if (block.Instructions.Count < 2 || block.Instructions[^2] is not IrCall call
        || call.Callee is not IrFunction callee || ReferenceEquals(caller, callee)
        || !ReferenceEquals(caller.Module, callee.Module) || callee.IsDeclaration || GlobalDce.IsEntry(callee)
        || callee.NoInline || callee.HasErrorHandler || callee.HasInlineAsm || callee.ReturnsClosure
        || callee.IsVarArgs || !IsTailStackAbi(callee) || call.Convention != callee.Convention
        || call.ArgCount != callee.Parameters.Count
        || !Equals(caller.ReturnType, call.Type) || !Equals(callee.ReturnType, call.Type))
      return null;

    // A non-void result must be returned directly in this block. For a SUB the empty return
    // path may be shared with another predecessor, and requires no result materialization.
    var ret = call.Type.IsVoid ? TailRecursion.ReturnAfter(block) : block.Terminator as IrRet;
    if (ret is null || (call.Type.IsVoid ? ret.HasValue : !ReferenceEquals(ret.Value, call)))
      return null;
    return call.Users.All(user => ReferenceEquals(user, ret)) ? call : null;
  }

  private bool SelectTailTransfer(IrCall call) {
    var callee = (IrFunction)call.Callee;
    var abi = X86CallAbi.For(call.Convention);
    var arguments = abi.StackArgumentOrder == X86StackArgumentOrder.RightToLeft
      ? call.Args.Reverse() : call.Args;
    var bytes = 0;
    foreach (var argument in arguments) {
      if (!this.PushStackCallArgument(argument, callee.Name, out var size))
        return false;
      bytes += size;
    }
    // A return terminator with an explicit target and staged byte count. Keeping this a return
    // makes the CFG and frame-preservation passes treat it as an exit, not a local branch.
    this._current.Instructions.Add(new MInstr(MOpcode.Ret,
      [new MOperand.LabelRef(callee.Name), new MOperand.Immediate(bytes)],
      new MInstrEffect([], [], false, true, true, true), clobbers: _callClobbers));
    return true;
  }
}
