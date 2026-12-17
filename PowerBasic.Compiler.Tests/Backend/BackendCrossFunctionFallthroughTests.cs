using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendCrossFunctionFallthroughTests {

  [TestCase(true)]
  [TestCase(false)]
  public void Emit_GivenBackwardSourceOrder_WhenPlaced_ThenPreservesBothEntriesAndStack(bool optimize) {
    var module = new IrModule("fallthrough");
    var b = module.AddFunction(new IrFunction("B", IrType.I16));
    new IrBuilder(b.CreateBlock("entry")).Ret(new IrConstantInt(IrType.I16, 42));
    var a = module.AddFunction(new IrFunction("A", IrType.I16));
    var builder = new IrBuilder(a.CreateBlock("entry"));
    builder.Ret(builder.Call(IrType.I16, b));

    var plan = CrossFunctionFallthrough.Plan(Lower(module, optimize), optimize);
    Assert.That(plan.Select(item => item.Function.Source.Name),
      Is.EqualTo(optimize ? new[] { "A", "B" } : new[] { "B", "A" }));
    Assert.That(plan.Select(item => item.IsFallThroughTarget), Is.EqualTo(new[] { false, optimize }));

    var asm = new Assembler { EnableJumpRelaxation = true };
    var labels = module.Functions.ToDictionary(f => f.Name, f => asm.DefineLabel(f.Name));
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.BP, (Imm)0x1234);
    foreach (var name in new[] { "A", "B" }) {
      asm.Call(labels[name]);
      asm.Cmp(Reg.AX, (Imm)42);
      asm.J(Condition.NotEqual, fail);
      asm.Cmp(Reg.SP, (Imm)0x4000);
      asm.J(Condition.NotEqual, fail);
      asm.Cmp(Reg.BP, (Imm)0x1234);
      asm.J(Condition.NotEqual, fail);
    }
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);

    foreach (var (function, isFallThroughTarget) in plan) {
      if (!isFallThroughTarget)
        asm.AlignCode(16);
      asm.MarkLabel(labels[function.Source.Name]);
      MachineEmitter.EmitFunction(asm, function.Function, function.Allocation, [], 0,
        name => labels[name], allowFrameElision: true);
    }
    Assert.That(asm.LabelReferences().Count(reference => ReferenceEquals(reference.Target, labels["B"])),
      Is.EqualTo(2), "the tail transfer is still explicit before final relaxation");
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(asm.LabelReferences().Count(reference => ReferenceEquals(reference.Target, labels["B"])),
        Is.EqualTo(optimize ? 1 : 2), "only the ordinary entry call remains after optimized placement");
      Assert.That(Cpu8086.Run(image).ExitCode, Is.Zero);
    });
  }

  [Test]
  public void Plan_GivenCycleAndCompetingPredecessor_ThenSelectsOnlyOneLinearChain() {
    var module = new IrModule("cycle");
    var a = module.AddFunction(new IrFunction("A", IrType.Void));
    var b = module.AddFunction(new IrFunction("B", IrType.Void));
    var c = module.AddFunction(new IrFunction("C", IrType.Void));
    TailCall(a, b);
    TailCall(b, a);
    TailCall(c, b);

    var plan = CrossFunctionFallthrough.Plan(Lower(module, true), true);
    Assert.That(plan.Select(item => item.Function.Source.Name), Is.EqualTo(new[] { "A", "B", "C" }));
    Assert.That(plan.Select(item => item.IsFallThroughTarget), Is.EqualTo(new[] { false, true, false }));
  }

  [Test]
  public void Plan_GivenMissingTargetOrDisabledPlacement_ThenKeepsOriginalOrder() {
    var module = new IrModule("missing");
    var b = module.AddFunction(new IrFunction("B", IrType.Void));
    new IrBuilder(b.CreateBlock("entry")).Ret();
    var a = module.AddFunction(new IrFunction("A", IrType.Void));
    TailCall(a, b);
    var machines = Lower(module, true);
    Assert.That(CrossFunctionFallthrough.Plan(machines, false).Select(item => item.Function.Source.Name),
      Is.EqualTo(new[] { "B", "A" }));
    Assert.That(CrossFunctionFallthrough.Plan([machines[1]], true).Single().IsFallThroughTarget, Is.False);
  }

  private static void TailCall(IrFunction caller, IrFunction callee) {
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    builder.Call(IrType.Void, callee);
    builder.Ret();
  }

  private static IrMachineFunction[] Lower(IrModule module, bool optimize)
    => module.Functions.Select(function => {
      Assert.That(IrMachinePipeline.TryLowerFunction(function, new SelectionTarget(Optimize: optimize),
        out var machine, out var error), Is.True, error);
      return machine!;
    }).ToArray();
}
