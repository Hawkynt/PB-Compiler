using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class MacroFusionPlacementTests {

  private static Assembler Create(string cpu, bool schedule = true) => new() {
    EnableSchedule = schedule,
    Allow386Jcc = true,
    ScheduleCost = TargetCost.For(RuntimeTarget.For(cpu), true, false),
  };

  [TestCase("8086", false)]
  [TestCase("80586", false)]
  [TestCase("686", false)]
  [TestCase("SSE2", false)]
  [TestCase("SSSE3", true)]
  [TestCase("AVX", true)]
  public void Schedule_GivenIndependentMove_WhenTargetSelected_ThenOnlyModernTargetsSinkCompare(
      string cpu, bool fuse) {
    var asm = Create(cpu);
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Mov(Reg.DX, Reg.CX);
    asm.JShort(Condition.Equal, done);
    asm.MarkLabel(done);
    asm.Ret();
    byte[] expected = fuse
      ? [0x89, 0xCA, 0x39, 0xD8, 0x74, 0x00, 0xC3]
      : [0x39, 0xD8, 0x89, 0xCA, 0x74, 0x00, 0xC3];
    Assert.That(asm.ToArray(), Is.EqualTo(expected));
  }

  [TestCase("SSSE3", Condition.Less, false)]
  [TestCase("SSSE3", Condition.Below, true)]
  [TestCase("SSE42", Condition.Less, true)]
  [TestCase("AVX", Condition.Parity, false)]
  public void Schedule_GivenCompareCondition_ThenUsesTargetPolicy(string cpu, Condition condition, bool fuse) {
    var asm = Create(cpu);
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, (Imm)7);
    asm.Mov(Reg.DX, Reg.CX);
    asm.JShort(condition, done);
    asm.MarkLabel(done);
    asm.Ret();
    Assert.That(asm.ToArray()[0], Is.EqualTo(fuse ? 0x89 : 0x83));
  }

  [Test]
  public void Schedule_GivenZeroCompare_ThenCanonicalTestIsAdjacentToSignedBranch() {
    var asm = Create("SSSE3");
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Mov(Reg.DX, Reg.CX);
    asm.JShort(Condition.Less, done);
    asm.MarkLabel(done);
    asm.Ret();
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x89, 0xCA, 0x85, 0xC0, 0x7C, 0, 0xC3 }));
  }

  [Test]
  public void Schedule_GivenAdjacentMemoryCompare_ThenOrdinarySchedulingCannotSeparatePair() {
    var asm = Create("SSSE3");
    var done = asm.DefineLabel();
    asm.Mov(Reg.DX, Reg.CX);
    asm.Mov(Reg.SI, Reg.DI);
    asm.Cmp(Reg.AX, Mem.Word(Reg.BP, 2));
    asm.JShort(Condition.Equal, done);
    asm.MarkLabel(done);
    asm.Ret();
    Assert.That(asm.ToArray()[4..7], Is.EqualTo(new byte[] { 0x3B, 0x46, 0x02 }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Schedule_GivenConflictingMoveOrFlagConsumer_ThenCompareCannotSink(bool readsFlags) {
    var asm = Create("AVX");
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Reg.BX);
    if (readsFlags)
      asm.Adc(Reg.DX, Reg.CX);
    else
      asm.Mov(Reg.AX, Reg.CX);
    asm.JShort(Condition.Equal, done);
    asm.MarkLabel(done);
    asm.Ret();
    Assert.That(asm.ToArray()[0..2], Is.EqualTo(new byte[] { 0x39, 0xD8 }));
  }

  [TestCase("memory-immediate")]
  [TestCase("label")]
  [TestCase("branch-label")]
  [TestCase("gap")]
  [TestCase("disabled")]
  public void Schedule_GivenIneligiblePairOrBarrier_ThenCompareStaysFirst(string barrier) {
    var asm = Create("AVX", barrier != "disabled");
    var done = asm.DefineLabel();
    if (barrier == "memory-immediate")
      asm.Cmp(Mem.Word(Reg.BP, 2), (Imm)7);
    else
      asm.Cmp(Reg.AX, Reg.BX);
    if (barrier == "label")
      asm.MarkLabel(asm.DefineLabel());
    if (barrier == "gap")
      asm.Nop();
    asm.Mov(Reg.DX, Reg.CX);
    if (barrier == "branch-label")
      asm.MarkLabel(asm.DefineLabel());
    asm.JShort(Condition.Equal, done);
    asm.MarkLabel(done);
    asm.Ret();
    Assert.That(asm.ToArray()[0], Is.EqualTo(barrier == "memory-immediate" ? 0x83 : 0x39));
  }
}
