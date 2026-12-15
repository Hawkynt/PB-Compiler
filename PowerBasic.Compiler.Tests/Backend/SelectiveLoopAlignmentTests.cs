using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class SelectiveLoopAlignmentTests {

  [Test]
  public void Align_GivenProcedureAndLoopPadding_ThenCountersDistinguishThem() {
    var asm = new Assembler();
    asm.Nop();
    asm.AlignCode(16);
    asm.Nop();
    asm.AlignLoopCode(16);
    Assert.Multiple(() => {
      Assert.That(asm.CodeAlignmentPaddingBytes, Is.EqualTo(30));
      Assert.That(asm.LoopAlignmentPaddingBytes, Is.EqualTo(15));
    });
  }

  [Test]
  public void FindLoopHeaders_GivenBackwardExitAndRealCycle_ThenOnlyRepeatedTargetsQualify() {
    var function = new X86MachineFunction("layout");
    var entry = new MBlock("entry");
    var exit = new MBlock("exit");
    var header = new MBlock("header");
    var latch = new MBlock("latch");
    entry.Successors.AddRange(["header", "exit"]);
    header.Successors.Add("latch");
    latch.Successors.AddRange(["header", "exit"]);
    function.Blocks.AddRange([entry, exit, header, latch]);

    Assert.That(MachineEmitter.FindLoopHeaders(function), Is.EquivalentTo(new[] { "header" }));
  }

  [TestCase(0, false)]
  [TestCase(3, false)]
  [TestCase(7, false)]
  [TestCase(8, true)]
  [TestCase(100, true)]
  [TestCase(null, true)]
  public void Emit_GivenCanonicalLoop_WhenSpeedOptimized_ThenOnlyColdLoopsSkipPadding(int? trips, bool expectPadding) {
    // Try two entry offsets so an already-aligned target cannot hide a request for padding.
    var padding = EmitAndRun(trips, 0, true) + EmitAndRun(trips, 1, true);
    Assert.That(padding > 0, Is.EqualTo(expectPadding));
  }

  [TestCase(3)]
  [TestCase(100)]
  public void Emit_GivenAlignmentDisabled_ThenNoPaddingAndSameResult(int trips)
    => Assert.That(EmitAndRun(trips, 0, false), Is.Zero);

  private static int EmitAndRun(int? trips, int prefix, bool align) {
    var argument = new IrArgument(IrType.I16, 0, "bound");
    var function = new IrFunction("Count", IrType.I16, trips.HasValue ? [] : [argument]);
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    IrValue bound = trips is { } count ? new IrConstantInt(IrType.I16, count) : argument;
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, bound));
    header.Append(new IrCondBr(test, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(next, body);
    exit.Append(new IrRet(counter));

    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true, CpuLevel: 586);
    Assert.That(IrMachinePipeline.TryLowerFunction(function, target, out var machine, out var error), Is.True, error);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out error), Is.True, error);
    var asm = new Assembler();
    var callee = asm.DefineLabel("Count");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    if (!trips.HasValue) {
      asm.Mov(Reg.AX, (Imm)100);
      asm.Push(Reg.AX);
    }
    asm.Call(callee);
    asm.Cmp(Reg.AX, (Imm)(trips ?? 100));
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    for (var i = 0; i < prefix; ++i)
      asm.Nop();
    asm.MarkLabel(callee);
    MachineEmitter.EmitFunction(asm, machine!.Function, machine.Allocation,
      layout.ParameterOffsets, layout.ParameterBytes, alignLoops: align);
    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
    TestContext.WriteLine(string.Join("\n", machine.Function.Blocks.Select(block =>
      $"{block.Label} (align={block.LoopAlignmentPreference}): {string.Join(", ", block.Successors)}")));
    return asm.LoopAlignmentPaddingBytes;
  }
}
