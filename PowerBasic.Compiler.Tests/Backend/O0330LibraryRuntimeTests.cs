using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0330 — library calls must retain their segmented DOS ABI after instruction selection.</summary>
[TestFixture]
public sealed class O0330LibraryRuntimeTests {

  [Test]
  public void Select_GivenForwardOverlapInStackStorage_ThenCallsTheCopyKernelWithBothStackSegments() {
    var copy = new IrFunction("rt_mem_copy", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2),
    ]);
    var fn = new IrFunction("shift_left", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var buffer = entry.Append(new IrAlloca(IrType.I8) { Count = 16 });
    var source = entry.Append(new IrGep(buffer, new IrConstantInt(IrType.I32, 2)));
    entry.Append(new IrCall(IrType.Void, copy, [buffer, source, new IrConstantInt(IrType.I32, 10)]));
    entry.Append(new IrRet());

    var instructions = Select(fn);
    var call = instructions.FindIndex(instruction => instruction.Opcode == MOpcode.Call
      && instruction.Operands is [MOperand.LabelRef { Name: "rt_memcpy" }]);
    Assert.That(call, Is.GreaterThanOrEqualTo(0));
    var segments = instructions.Take(call).Where(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [MOperand.Register { Reg.Physical: Reg.DX or Reg.BX },
        MOperand.Register { Reg.Physical: Reg.SS }]);
    Assert.That(segments, Has.Exactly(2).Items);
  }

  [TestCase(0)]
  [TestCase(255)]
  public void Select_GivenBoundedByteSearchInStackStorage_ThenCallsTheScanKernelWithItsStackSegment(int needle) {
    var scan = new IrFunction("rt_mem_scan", IrType.I32, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
      new IrArgument(IrType.I32, 2),
    ]);
    var fn = new IrFunction("find_byte", IrType.I32);
    var entry = fn.CreateBlock("entry");
    var buffer = entry.Append(new IrAlloca(IrType.I8) { Count = 16 });
    var start = entry.Append(new IrGep(buffer, new IrConstantInt(IrType.I32, 2)));
    var index = entry.Append(new IrCall(IrType.I32, scan, [
      start, new IrConstantInt(IrType.I8, needle), new IrConstantInt(IrType.I32, 10),
    ]));
    entry.Append(new IrRet(index));

    var instructions = Select(fn);
    var call = instructions.FindIndex(instruction => instruction.Opcode == MOpcode.Call
      && instruction.Operands is [MOperand.LabelRef { Name: "rt_mem_scan" }]);
    Assert.That(call, Is.GreaterThanOrEqualTo(0));
    Assert.That(instructions.Take(call), Has.Some.Matches<MInstr>(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [MOperand.Register { Reg.Physical: Reg.BX },
        MOperand.Register { Reg.Physical: Reg.SS }]));
  }

  private static List<MInstr> Select(IrFunction fn) {
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var machine = InstructionSelector.TrySelect(fn, out var reason, new SelectionTarget(Optimize: true));
    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    return machine!.AllInstructions.ToList();
  }
}
