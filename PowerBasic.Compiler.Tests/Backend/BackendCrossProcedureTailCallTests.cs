using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendCrossProcedureTailCallTests {

  [TestCase(0, 0, true)]
  [TestCase(1, 3, true)]
  [TestCase(3, 1, true)]
  [TestCase(2, 2, true)]
  [TestCase(1, 3, false)]
  public void Select_GivenDirectTailCall_WhenOptimized_ThenReusesReturnAddress(
      int incoming, int outgoing, bool optimize) {
    var module = new IrModule("tail");
    var target = module.AddFunction(new IrFunction("B", IrType.Void,
      Enumerable.Range(0, outgoing).Select(i => new IrArgument(IrType.I16, i))));
    target.CreateBlock("entry").Append(new IrRet());
    var caller = module.AddFunction(new IrFunction("A", IrType.Void,
      Enumerable.Range(0, incoming).Select(i => new IrArgument(IrType.I16, i))));
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    builder.Call(IrType.Void, target,
      Enumerable.Range(0, outgoing).Select(i => (IrValue)new IrConstantInt(IrType.I16, i + 1)).ToArray());
    builder.Br(caller.CreateBlock("exit"));
    new IrBuilder(caller.Blocks[1]).Ret();

    var machine = InstructionSelector.TrySelect(caller, out var reason, new SelectionTarget(Optimize: optimize));
    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToArray();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Call), Is.EqualTo(!optimize));
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Ret
        && i.Operands is [MOperand.LabelRef { Name: "B" }, MOperand.Immediate { Value: var bytes }]
        && bytes == outgoing * 2), Is.EqualTo(optimize));
    });
  }

  [TestCase("work")]
  [TestCase("external")]
  [TestCase("noinline")]
  [TestCase("handler")]
  [TestCase("asm")]
  [TestCase("cdecl")]
  [TestCase("escape")]
  [TestCase("main")]
  public void Select_GivenUnprovedTailTransfer_ThenOrdinaryCallRemains(string reason) {
    var module = new IrModule("tail");
    var convention = reason == "cdecl" ? IrCallConvention.Cdecl : IrCallConvention.Basic;
    var target = module.AddFunction(new IrFunction("B", IrType.I16) {
      NoInline = reason == "noinline", Convention = convention,
    });
    if (reason != "external")
      new IrBuilder(target.CreateBlock("entry")).Ret(new IrConstantInt(IrType.I16, 1));
    var caller = module.AddFunction(new IrFunction(reason == "main" ? "main" : "A", IrType.I16) {
      HasErrorHandler = reason == "handler", HasInlineAsm = reason == "asm",
    });
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    if (reason == "escape") {
      var local = builder.Alloca(IrType.I16);
      builder.Cast(IrCastOp.PtrToInt, local, IrType.I16);
    }
    var call = builder.Call(IrType.I16, target, convention, []);
    builder.Ret(reason == "work" ? builder.Add(call, new IrConstantInt(IrType.I16, 1)) : call);

    var machine = InstructionSelector.TrySelect(caller, out var decline, new SelectionTarget(Optimize: true));
    Assert.That(machine, Is.Not.Null, decline);
    Assert.That(machine!.AllInstructions.Any(i => i.Opcode == MOpcode.Call), Is.True);
  }

  [Test]
  public void Select_GivenReturnedIntegerCall_ThenForwardsTheResultDirectly() {
    var module = new IrModule("tail");
    var target = module.AddFunction(new IrFunction("B", IrType.I16));
    new IrBuilder(target.CreateBlock("entry")).Ret(new IrConstantInt(IrType.I16, 42));
    var caller = module.AddFunction(new IrFunction("A", IrType.I16));
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    builder.Ret(builder.Call(IrType.I16, target));

    var machine = InstructionSelector.TrySelect(caller, out var reason, new SelectionTarget(Optimize: true));
    Assert.That(machine, Is.Not.Null, reason);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode), Is.EqualTo(new[] { MOpcode.Ret }));
    Assert.That(machine.AllInstructions.Single().Operands,
      Is.EqualTo(new MOperand[] { new MOperand.LabelRef("B"), new MOperand.Immediate(0) }));
  }

  [TestCase(0, false, 123)]
  [TestCase(1, false, 81)]
  [TestCase(8, false, 123)]
  [TestCase(0, true, 123)]
  [TestCase(1, true, 81)]
  [TestCase(8, true, 123)]
  [TestCase(6001, true, 81)]
  public void Execute_GivenUnequalFrames_WhenTailRecursing_ThenResultAndCallerStackSurvive(
      int depth, bool optimize, int expected) {
    // Construct the two bodies directly so inlining cannot turn this into a self-call.
    var module = new IrModule("tail");
    var a = module.AddFunction(new IrFunction("A", IrType.I16, [new IrArgument(IrType.I16, 0)]));
    var padding = module.AddFunction(new IrFunction("Padding", IrType.Void));
    new IrBuilder(padding.CreateBlock("entry")).Ret();
    var b = module.AddFunction(new IrFunction("B", IrType.I16,
      [new IrArgument(IrType.I16, 0), new IrArgument(IrType.I16, 1), new IrArgument(IrType.I16, 2)]));
    BuildRecursion(a, b, false);
    BuildRecursion(b, a, true);

    var asm = new Assembler { EnableJumpRelaxation = true };
    var labels = module.Functions.ToDictionary(f => f.Name, f => asm.DefineLabel(f.Name));
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.BP, (Imm)0x1234);
    asm.Mov(Reg.AX, (Imm)depth);
    asm.Push(Reg.AX);
    asm.Call(labels["A"]);
    asm.Cmp(Reg.AX, (Imm)expected);
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.SP, (Imm)0x4000);
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.BP, (Imm)0x1234);
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);

    var machines = new List<IrMachineFunction>();
    foreach (var function in module.Functions) {
      Assert.That(IrMachinePipeline.TryLowerFunction(function, new SelectionTarget(Optimize: optimize),
        out var machine, out var error), Is.True, error);
      Assert.That(machine!.Function.AllInstructions.Any(i => i.Opcode == MOpcode.Ret
        && i.Operands is [MOperand.LabelRef, MOperand.Immediate]),
        Is.EqualTo(optimize && !ReferenceEquals(function, padding)));
      machines.Add(machine!);
    }
    var order = TailCallLayout.Order(machines, machine => machine.Function, optimize);
    if (optimize) {
      var placed = order.ToArray();
      Assert.That(Math.Abs(Array.IndexOf(placed, machines[0]) - Array.IndexOf(placed, machines[2])),
        Is.EqualTo(1));
    }
    else
      Assert.That(order, Is.EqualTo(machines));
    foreach (var machine in order) {
      Assert.That(X86CallAbi.TryDefinitionStackLayout(machine.Source, out var layout, out var error), Is.True, error);
      asm.MarkLabel(labels[machine.Source.Name]);
      MachineEmitter.EmitFunction(asm, machine.Function, machine.Allocation,
        layout.ParameterOffsets, layout.ParameterBytes, name => labels[name], allowFrameElision: true);
    }

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero,
      "the returned integer, original SP and saved BP must all survive");
  }

  private static void BuildRecursion(IrFunction caller, IrFunction callee, bool wideFrame) {
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    var done = caller.CreateBlock("done");
    var again = caller.CreateBlock("again");
    var n = caller.Parameters[0];
    builder.CondBr(builder.Cmp(IrCmpPred.Eq, n, new IrConstantInt(IrType.I16, 0)), done, again);

    builder.Position(done);
    builder.Ret(wideFrame
      ? builder.Add(builder.Mul(caller.Parameters[1], new IrConstantInt(IrType.I16, 10)), caller.Parameters[2])
      : new IrConstantInt(IrType.I16, 123));

    builder.Position(again);
    var next = builder.Sub(n, new IrConstantInt(IrType.I16, 1));
    IrValue[] arguments = wideFrame ? [next]
      : [next, new IrConstantInt(IrType.I16, 7), new IrConstantInt(IrType.I16, 11)];
    builder.Ret(builder.Call(IrType.I16, callee, arguments));
  }
}
