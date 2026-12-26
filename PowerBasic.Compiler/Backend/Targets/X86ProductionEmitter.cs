using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend.Targets;

/// <summary>
/// Production x86-16 emission: the selected and allocated machine function, encoded by
/// <see cref="MachineEmitter"/>, which owns the PowerBASIC stack ABI, frame layout, far and data
/// operands, runtime symbol resolution and verbatim inline assembly.
/// </summary>
public static class X86ProductionEmitter {
  public static void EmitFunction(
      Assembler assembler,
      IrMachineFunction function,
      int[] parameterOffsets,
      int calleeCleanupBytes,
      Func<string, Label?>? calleeLabel,
      Func<string, Mem?>? dataCellOf,
      Action<Assembler>? emitEpilogue = null,
      bool alignLoops = false,
      bool allowFrameElision = false,
      IReadOnlyList<Reg>? registerSpills = null,
      Func<string, IAsmSymbolResolver, bool>? emitInlineAsm = null,
      Action<MBlock, Label, Label>? observeBlock = null,
      Label? procedureEntry = null,
      Action<Action>? deferShutdown = null,
      Action<MBlock>? afterBlock = null,
      FarCalls? far = null) {
    ArgumentNullException.ThrowIfNull(assembler);
    ArgumentNullException.ThrowIfNull(function);
    if (deferShutdown is not null && (function.Source.HasInlineAsm || function.Source.HasErrorHandler
        || function.Source.AddressTakenBlocks().Count != 0))
      deferShutdown = null;

    MachineEmitter.EmitProfiledFunction(
      assembler,
      function.Function,
      function.Allocation,
      parameterOffsets,
      calleeCleanupBytes,
      function.Source,
      calleeLabel,
      dataCellOf,
      emitEpilogue,
      alignLoops,
      allowFrameElision,
      registerSpills,
      emitInlineAsm,
      observeBlock,
      procedureEntry,
      deferShutdown,
      afterBlock,
      allowLeafRegisterSaveElision: !function.Source.HasErrorHandler && !function.Source.HasInlineAsm,
      far: far);
  }
}
