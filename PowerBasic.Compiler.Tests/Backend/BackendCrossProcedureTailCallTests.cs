using PowerBasic.Compiler.Backend;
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
}
