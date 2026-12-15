using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendCrossProcedureTailCallTests {

  [TestCase(0, 0, true, true, false)]
  [TestCase(1, 3, true, true, false)]
  [TestCase(3, 1, true, true, false)]
  [TestCase(2, 2, true, true, false)]
  [TestCase(0, 6, true, true, false)]
  [TestCase(1, 3, false, false, false)]
  [TestCase(1, 3, true, false, true)]
  public void Execute_GivenDirectSubCall_ThenOnlyOptimizedTailCallsReuseTheBoundary(
      int incoming, int outgoing, bool optimize, bool expectTail, bool afterWork) {
    var module = new IrModule("tail");
    var caller = module.AddFunction(new IrFunction("A", IrType.Void, Parameters(incoming)));
    var callee = module.AddFunction(new IrFunction("B", IrType.Void, Parameters(outgoing)));
    callee.CreateBlock("b").Append(new IrRet());
    var after = module.AddFunction(new IrFunction("after", IrType.Void));

    var entry = caller.CreateBlock("entry");
    var exit = caller.CreateBlock("exit");
    entry.Append(new IrCall(IrType.Void, callee, Enumerable.Range(0, outgoing)
      .Select(i => (IrValue)new IrConstantInt(IrType.I16, 10 + i)).ToArray()));
    if (afterWork)
      entry.Append(new IrCall(IrType.Void, after, []));
    entry.Append(new IrBr(exit));
    exit.Append(new IrRet());

    Assert.That(IrMachinePipeline.TryLowerFunction(caller, new SelectionTarget(Optimize: optimize),
      out var machine, out var error), Is.True, error);
    var asm = new Assembler();
    var a = asm.Lbl("A");
    var b = asm.Lbl("B");
    var follow = asm.Lbl("after");
    var returned = asm.Lbl("returned");
    var fail = asm.Lbl("fail");

    asm.Mov(Reg.BP, 0x1234);
    for (var i = 0; i < incoming; ++i) {
      asm.Mov(Reg.AX, 100 + i);
      asm.Push(Reg.AX);
    }
    asm.Call(a);
    asm.MarkLabel(returned);
    asm.Cmp(Reg.SP, 2048);
    asm.Jne(fail);
    asm.Cmp(Reg.BP, 0x1234);
    asm.Jne(fail);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    asm.MarkLabel(a);
    MachineEmitter.EmitFunction(asm, machine!.Function, machine.Allocation,
      Offsets(incoming), incoming * 2, name => asm.Lbl(name), allowFrameElision: true);
    asm.MarkLabel(follow);
    asm.Ret();

    // Observe the actual return address, not just output: a CALL/RET pair computes the same
    // values but B would see a return address inside A instead of the driver's continuation.
    asm.MarkLabel(b);
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.SP);
    asm.Mov(Reg.AX, Imm.OffsetOf(returned));
    asm.Cmp(Reg.AX, Mem.Word(Reg.BP, 2));
    if (expectTail)
      asm.Jne(fail);
    else
      asm.Je(fail);
    for (var i = 0; i < outgoing; ++i) {
      asm.Cmp(Mem.Word(Reg.BP, Offsets(outgoing)[i]), 10 + i);
      asm.Jne(fail);
    }
    asm.Pop(Reg.BP);
    if (outgoing == 0)
      asm.Ret();
    else
      asm.Ret((ushort)(outgoing * 2));

    // Separate SS and DS, so argument copying cannot accidentally rely on their equality.
    var image = new MzExeWriter(asm.ToArray());
    image.SetStackAfterImage(2048);
    Assert.That(Cpu8086.Run(image.ToArray()).ExitCode, Is.Zero);
  }

  [TestCase("ordinary")]
  [TestCase("handler")]
  [TestCase("assembly")]
  [TestCase("noinline")]
  [TestCase("external")]
  [TestCase("self")]
  [TestCase("caller-clean-growth")]
  public void Analyze_GivenFrameOrAbiConstraint_ThenOnlySafeSiblingCallIsAccepted(string constraint) {
    var module = new IrModule("tail");
    var convention = constraint == "caller-clean-growth" ? IrCallConvention.Cdecl : IrCallConvention.Basic;
    var caller = module.AddFunction(new IrFunction("A", IrType.Void) {
      Convention = convention,
      HasErrorHandler = constraint == "handler",
      HasInlineAsm = constraint == "assembly",
    });
    var callee = constraint == "self" ? caller : module.AddFunction(new IrFunction("B", IrType.Void,
      Parameters(constraint == "caller-clean-growth" ? 1 : 0)) {
      Convention = convention,
      NoInline = constraint == "noinline",
    });
    if (callee != caller && constraint != "external")
      callee.CreateBlock("b").Append(new IrRet());
    var entry = caller.CreateBlock("entry");
    var arguments = constraint == "caller-clean-growth"
      ? new IrValue[] { new IrConstantInt(IrType.I16, 1) } : [];
    var call = new IrCall(IrType.Void, callee, arguments, convention);
    entry.Append(call);
    entry.Append(new IrRet());

    Assert.That(CrossProcedureTailCall.Analyze(caller).ContainsKey(call), Is.EqualTo(constraint == "ordinary"));
  }

  private static IrArgument[] Parameters(int count)
    => Enumerable.Range(0, count).Select(i => new IrArgument(IrType.I16, i)).ToArray();

  private static int[] Offsets(int count)
    => Enumerable.Range(0, count).Select(i => 4 + 2 * (count - i - 1)).ToArray();
}
