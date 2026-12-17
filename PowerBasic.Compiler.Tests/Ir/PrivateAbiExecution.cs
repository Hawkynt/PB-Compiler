using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.Targets;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>Execute the native ABI of constructed IR without depending on source lowering.</summary>
internal static class PrivateAbiExecution {

  internal static Cpu8086 Run(IrModule module, bool optimize = false) {
    var asm = new Assembler();
    var labels = module.Functions.ToDictionary(function => function.Name,
      function => asm.DefineLabel(function.Name), StringComparer.OrdinalIgnoreCase);
    var entry = module.FindFunction("main")!;
    asm.Call(labels[entry.Name]);
    if (entry.ReturnType.IsVoid)
      asm.Mov(Reg.AX, (Imm)0x4C00);
    else
      asm.Mov(Reg.AH, (Imm)0x4C);
    asm.Int(0x21);

    var target = new SelectionTarget(Optimize: optimize, OptimizeSpeed: optimize);
    foreach (var function in module.Functions) {
      Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
      Assert.That(IrMachinePipeline.TryLowerFunction(function, target, out var machine, out decline), Is.True, decline);
      asm.MarkLabel(labels[function.Name]);
      var bytes = X86CallAbi.For(function.Convention).StackCleanup == X86StackCleanup.Callee
        ? layout.ParameterBytes : 0;
      X86ProductionEmitter.EmitFunction(asm, machine!, layout.ParameterOffsets, bytes,
        name => labels.GetValueOrDefault(name), null, registerSpills: layout.Spills);
    }

    return Cpu8086.Run(asm.ToArray());
  }
}
