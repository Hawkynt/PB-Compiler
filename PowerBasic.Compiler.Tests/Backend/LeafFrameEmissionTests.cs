using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class LeafFrameEmissionTests {

  private static X86MachineFunction Function(params (int VirtualId, int ArgumentIndex, int ByteDelta)[] loads) {
    var function = new X86MachineFunction("F") { HasArgumentPlan = true };
    function.ArgumentLoads.AddRange(loads);
    var entry = new MBlock("entry");
    entry.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.Add(entry);
    return function;
  }

  [Test]
  public void Emit_GivenWatcallLongInWordRegisters_ThenOnlyParallelMovesAndReturnRemain() {
    var function = Function((0, 0, 0), (1, 0, 2));
    var allocation = new Dictionary<int, Reg> { [0] = Reg.DX, [1] = Reg.AX };
    var actual = new Assembler();
    MachineEmitter.EmitFunction(actual, function, allocation, [-4], 0,
      allowFrameElision: true, registerSpills: [Reg.DX, Reg.AX]);

    var expected = new Assembler();
    expected.Xchg(Reg.DX, Reg.AX);
    expected.Ret();
    Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [Test]
  public void Emit_GivenMixedRegisterPairAndStackArgument_ThenBpIsOnlyNeededAtEntry() {
    var function = Function((0, 0, 0), (1, 1, 0), (2, 1, 2), (3, 2, 0));
    var allocation = new Dictionary<int, Reg> {
      [0] = Reg.AX, [1] = Reg.BX, [2] = Reg.CX, [3] = Reg.SI,
    };
    var actual = new Assembler();
    MachineEmitter.EmitFunction(actual, function, allocation, [-2, -6, 4], 0,
      allowFrameElision: true, registerSpills: [Reg.AX, Reg.CX, Reg.BX]);

    var expected = new Assembler();
    expected.Push(Reg.BP);
    expected.Mov(Reg.BP, Reg.SP);
    expected.Mov(Reg.SI, Mem.Word(Reg.BP, 4));
    expected.Pop(Reg.BP);
    expected.Ret();
    Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [Test]
  public void Emit_GivenNativeDwordArgumentLoad_ThenPairIsStillStagedThroughItsHome() {
    var function = Function((0, 0, 0));
    var allocation = new Dictionary<int, Reg> { [0] = Reg.EAX };
    var actual = new Assembler();
    MachineEmitter.EmitFunction(actual, function, allocation, [-4], 0,
      allowFrameElision: true, registerSpills: [Reg.DX, Reg.AX]);

    var expected = new Assembler();
    expected.Push(Reg.BP);
    expected.Mov(Reg.BP, Reg.SP);
    expected.Push(Reg.DX);
    expected.Push(Reg.AX);
    expected.Mov(Reg.EAX, Mem.Dword(Reg.BP, -4));
    expected.Mov(Reg.SP, Reg.BP);
    expected.Pop(Reg.BP);
    expected.Ret();
    Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [Test]
  public void Emit_GivenOptimizationDisabled_ThenKeepsPersistentFrameAndPairHomes() {
    var function = Function((0, 0, 0), (1, 0, 2));
    var allocation = new Dictionary<int, Reg> { [0] = Reg.AX, [1] = Reg.DX };
    var actual = new Assembler();
    MachineEmitter.EmitFunction(actual, function, allocation, [-4], 0,
      allowFrameElision: false, registerSpills: [Reg.DX, Reg.AX]);

    var expected = new Assembler();
    expected.Push(Reg.BP);
    expected.Mov(Reg.BP, Reg.SP);
    expected.Push(Reg.DX);
    expected.Push(Reg.AX);
    expected.Mov(Reg.AX, Mem.Word(Reg.BP, -4));
    expected.Mov(Reg.DX, Mem.Word(Reg.BP, -2));
    expected.Mov(Reg.SP, Reg.BP);
    expected.Pop(Reg.BP);
    expected.Ret();
    Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
  }
}
