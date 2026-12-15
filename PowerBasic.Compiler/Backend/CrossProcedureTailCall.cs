using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Backend;

/// <summary>The stack contract of a near sibling call. Cleanup bytes are distinct from stack bytes.</summary>
internal readonly record struct X86TailCallPlan(
  int CallerCleanupBytes, int CalleeStackBytes, int CalleeCleanupBytes, bool HasRegisterArguments);

/// <summary>O0213: prove the tail position in IR and reuse the frame at final x86-16 emission.</summary>
internal static class CrossProcedureTailCall {

  internal static Dictionary<IrCall, X86TailCallPlan> Analyze(IrFunction caller) {
    var plans = new Dictionary<IrCall, X86TailCallPlan>();
    if (caller.Module is null || caller.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
        || !caller.ReturnType.IsVoid || caller.IsVarArgs || HasFrameObserver(caller)
        || !X86CallAbi.TryDefinitionStackLayout(caller, out var incoming, out _))
      return plans;

    var escapes = new IrPointerEscapeAnalysis();
    if (caller.AllInstructions.OfType<IrAlloca>().Any(slot => !escapes.DoesNotEscape(slot)))
      return plans;

    foreach (var block in caller.Blocks) {
      if (block.Instructions.Count < 2 || block.Instructions[^2] is not IrCall call
          || !call.Type.IsVoid || TailRecursion.ReturnAfter(block) is not { HasValue: false }
          || call.Callee is not IrFunction callee || ReferenceEquals(caller, callee)
          || callee.Module != caller.Module || callee.IsDeclaration || callee.NoInline
          || !callee.ReturnType.IsVoid || callee.IsVarArgs || call.Convention != callee.Convention
          || call.ArgCount != callee.Parameters.Count || HasFrameObserver(callee)
          || !X86CallAbi.TryDefinitionStackLayout(callee, out var outgoing, out _))
        continue;

      var callerCleanup = CleanupBytes(caller, incoming);
      var calleeCleanup = CleanupBytes(callee, outgoing);
      // A caller-cleaned argument area cannot overwrite the original caller's live stack.
      // Bound the BP/SI-relative displacements to the signed 16-bit addressing range.
      if (outgoing.ParameterBytes - calleeCleanup > incoming.ParameterBytes - callerCleanup
          || incoming.ParameterBytes > short.MaxValue - 8 || outgoing.ParameterBytes > short.MaxValue - 8)
        continue;
      plans.Add(call, new(callerCleanup, outgoing.ParameterBytes, calleeCleanup, outgoing.Spills.Count != 0));
    }
    return plans;
  }

  private static int CleanupBytes(IrFunction function, X86DefinitionStackLayout layout)
    => X86CallAbi.For(function.Convention).StackCleanup == X86StackCleanup.Callee ? layout.ParameterBytes : 0;

  private static bool HasFrameObserver(IrFunction function)
    => function.HasErrorHandler || function.HasInlineAsm
       || function.AllInstructions.Any(instruction =>
         instruction is IrAlloca { EnvRole: not ClosureEnvRole.None }
         || instruction.Operands.Any(operand => operand is IrBlockAddress)
         || instruction is IrCall { Callee: IrFunction { Name: "rt_efar_arm" or "rt_onerr_arm"
           or "rt_resume_mark" or "rt_onerr_resume_next" } });

  /// <summary>
  /// Scheduling, spilling and handler preservation can add work after a selected call. Require the
  /// FINAL machine path to contain only the ABI's caller cleanup (if any) and a void return.
  /// </summary>
  internal static Dictionary<MInstr, X86TailCallPlan> FindMachineSites(X86MachineFunction function, int cleanupBytes) {
    var sites = new Dictionary<MInstr, X86TailCallPlan>();
    for (var b = 0; b < function.Blocks.Count; ++b) {
      var instructions = function.Blocks[b].Instructions;
      for (var i = 0; i < instructions.Count; ++i) {
        var instruction = instructions[i];
        if (instruction.Opcode != MOpcode.Call || instruction.Operands.Count == 0
            || instruction.Operands[0] is not MOperand.LabelRef { TailCall: { } plan }
            || plan.CallerCleanupBytes != cleanupBytes)
          continue;
        var next = i + 1;
        var callerCleanup = plan.CalleeStackBytes - plan.CalleeCleanupBytes;
        if (callerCleanup != 0) {
          if (next >= instructions.Count || !IsStackCleanup(instructions[next], callerCleanup))
            continue;
          ++next;
        }
        if (ReturnsAfter(function, b, next))
          sites.Add(instruction, plan);
      }
    }
    return sites;
  }

  private static bool IsStackCleanup(MInstr instruction, int bytes)
    => instruction.Opcode == MOpcode.Add
       && instruction.Operands is [
         MOperand.Register { Reg: { IsVirtual: false, Physical: Reg.SP } },
         MOperand.Immediate { Value: var amount }] && amount == bytes;

  private static bool ReturnsAfter(X86MachineFunction function, int blockIndex, int index) {
    // At most one visit to each block is needed; a cycle cannot be an empty return path.
    for (var hops = 0; hops <= function.Blocks.Count; ++hops) {
      if (blockIndex < 0 || blockIndex >= function.Blocks.Count)
        return false;
      var instructions = function.Blocks[blockIndex].Instructions;
      if (index == instructions.Count) {
        ++blockIndex; // branch cleanup may have made this edge a physical fallthrough
        index = 0;
        continue;
      }
      if (index != instructions.Count - 1)
        return false;
      var instruction = instructions[index];
      if (instruction.Opcode == MOpcode.Ret)
        return true;
      if (instruction.Opcode != MOpcode.Jmp || instruction.Condition is not null
          || instruction.Operands is not [MOperand.LabelRef target])
        return false;
      blockIndex = function.Blocks.FindIndex(block => block.Label == target.Name);
      index = 0;
    }
    return false;
  }

  /// <summary>
  /// The normal call staging is already on SS:SP, with all arguments evaluated. The destination
  /// lies above that staging area even when the new frame grows into the old locals, so copy high
  /// words first. Save the original BP and return address before any overlapping write.
  /// </summary>
  internal static void Emit(Assembler asm, X86TailCallPlan plan, Label callee) {
    var returnOffset = 2 + plan.CallerCleanupBytes - plan.CalleeCleanupBytes;
    if (returnOffset == 2 && plan.CalleeStackBytes == 0) {
      asm.Mov(Reg.SP, Reg.BP);
      asm.Pop(Reg.BP);
      asm.Jmp(callee);
      return;
    }

    var savedBytes = 0;
    if (plan.HasRegisterArguments) {
      asm.Push(Reg.AX);
      asm.Push(Reg.DX);
      savedBytes = 4;
    }
    asm.Mov(Reg.SI, Reg.SP);
    asm.Mov(Reg.DI, Mem.Word(Reg.BP));
    asm.Mov(Reg.AX, Mem.Word(Reg.BP, 2));
    for (var word = plan.CalleeStackBytes - 2; word >= 0; word -= 2) {
      asm.Mov(Reg.DX, Mem.Word(Reg.SI, savedBytes + word).Ss());
      asm.Mov(Mem.Word(Reg.BP, returnOffset + 2 + word), Reg.DX);
    }
    asm.Mov(Mem.Word(Reg.BP, returnOffset), Reg.AX);
    if (plan.HasRegisterArguments) {
      asm.Pop(Reg.DX);
      asm.Pop(Reg.AX);
    }
    asm.Lea(Reg.SP, Mem.Word(Reg.BP, returnOffset));
    asm.Mov(Reg.BP, Reg.DI);
    asm.Jmp(callee);
  }
}
