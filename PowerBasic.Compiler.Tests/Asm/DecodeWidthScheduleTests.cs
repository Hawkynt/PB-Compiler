using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class DecodeWidthScheduleTests {
  [TestCase(CpuTier.Pentium, CostObjective.Size)]
  [TestCase(CpuTier.P6, CostObjective.Balanced)]
  public void RunSchedule_GivenNonSuperscalarSpeedCost_ThenKeepsLegacyOrder(CpuTier tier, CostObjective objective) {
    Assert.That(Assemble(tier, objective, true), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0x89, 0x56, 4, 0x89, 0x76, 6,
      0xBB, 0x11, 0x11, 0xB9, 0x22, 0x22, 0xBF, 0x33, 0x33,
    }));
  }

  /// <summary>
  /// A scalar SPEED target keeps the per-instruction cost schedule (O0092); decode-width placement
  /// (O0245) adds nothing there. These are that schedule's bytes, with no superscalar pairing.
  /// </summary>
  [TestCase(CpuTier.I8086, "894602BB1111B92222BF3333895604897606")]
  [TestCase(CpuTier.I80286, "894602BB1111B92222895604BF3333897606")]
  [TestCase(CpuTier.I80386, "894602BB1111B92222BF3333895604897606")]
  [TestCase(CpuTier.I80486, "894602BB1111B92222BF3333895604897606")]
  public void RunSchedule_GivenNonSuperscalarSpeedCost_ThenKeepsTheCostSchedule(CpuTier tier, string expected) {
    Assert.That(Convert.ToHexString(Assemble(tier, CostObjective.Speed, true)), Is.EqualTo(expected));
  }

  [Test]
  public void RunSchedule_GivenPentiumStoresAndMoves_ThenFillsPairs() {
    Assert.That(Assemble(CpuTier.Pentium, CostObjective.Speed, true), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0xBB, 0x11, 0x11,
      0x89, 0x56, 4, 0xB9, 0x22, 0x22,
      0x89, 0x76, 6, 0xBF, 0x33, 0x33,
    }));
  }

  [Test]
  public void RunSchedule_GivenP6StoresAndMoves_ThenFillsThreeDecoderGroups() {
    Assert.That(Assemble(CpuTier.P6, CostObjective.Speed, true), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0xBB, 0x11, 0x11, 0xB9, 0x22, 0x22,
      0x89, 0x56, 4, 0xBF, 0x33, 0x33, 0x89, 0x76, 6,
    }));
  }

  [Test]
  public void RunSchedule_GivenDisabledScheduler_ThenKeepsInputOrder() {
    Assert.That(Assemble(CpuTier.P6, CostObjective.Speed, false), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0xBB, 0x11, 0x11,
      0x89, 0x56, 4, 0xB9, 0x22, 0x22,
      0x89, 0x76, 6, 0xBF, 0x33, 0x33,
    }));
  }

  [TestCase(CpuTier.Pentium)]
  [TestCase(CpuTier.P6)]
  public void RunSchedule_GivenDependentChainAndLabel_ThenKeepsOrder(CpuTier tier) {
    var asm = new Assembler { EnableSchedule = true, Allow386Jcc = true,
      ScheduleCost = new TargetCost(tier, CostObjective.Speed) };
    asm.Mov(Mem.Word(Reg.BP, 2), Reg.AX);
    asm.Mov(Reg.DX, Mem.Word(Reg.BP, 2));
    asm.Add(Reg.DX, Reg.CX);
    asm.MarkLabel(asm.DefineLabel());
    asm.Mov(Mem.Word(Reg.BP, 4), Reg.DX);
    asm.Mov(Reg.BX, (Imm)0x1111);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0x8B, 0x56, 2, 0x01, 0xCA,
      0x89, 0x56, 4, 0xBB, 0x11, 0x11,
    }));
  }

  [TestCase(0x66, 3)] // operand-size prefix
  [TestCase(0x67, 4)] // address-size prefix
  [TestCase(0x26, 4)] // segment override
  [TestCase(0xD9, 3)] // unclassified x87
  [TestCase(0x11, 2)] // ADC: do not assume one micro-op
  [TestCase(0x19, 2)] // SBB: do not assume one micro-op
  [TestCase(0x89, 8)] // length boundary
  [TestCase(0x89, 0)] // invalid length
  public void Classify_GivenUncertainEncoding_ThenUsesSoloGroup(int opcode, int length) {
    var cost = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.That(DecodePlacement.Classify(cost, (byte)opcode, length, false, false),
      Is.EqualTo(DecodePlacement.Shape.Solo));
  }

  [Test]
  public void Classify_GivenKnownEncodings_ThenDistinguishesDecoderSlots() {
    var cost = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(DecodePlacement.Classify(cost, 0x89, 7, false, false), Is.EqualTo(DecodePlacement.Shape.Simple));
      Assert.That(DecodePlacement.Classify(cost, 0x8B, 3, true, false), Is.EqualTo(DecodePlacement.Shape.Simple));
      Assert.That(DecodePlacement.Classify(cost, 0x89, 3, false, true), Is.EqualTo(DecodePlacement.Shape.Primary));
      Assert.That(DecodePlacement.Classify(cost, 0x01, 3, true, true), Is.EqualTo(DecodePlacement.Shape.Primary));
    });
  }

  [Test]
  public void PreferSchedule_GivenEqualEstimatedGroups_ThenKeepsBaseline() {
    var cost = new TargetCost(CpuTier.P6, CostObjective.Speed);
    DecodePlacement.Shape[] shapes = [DecodePlacement.Shape.Simple, DecodePlacement.Shape.Primary,
      DecodePlacement.Shape.Simple];
    int[] baseline = [1, 2, 0];
    Assert.That(DecodePlacement.PreferSchedule(cost, shapes, (_, _) => false, i => i == 1, baseline),
      Is.SameAs(baseline));
  }

  [Test]
  public void PreferSchedule_GivenDependentPentiumPair_ThenFillsSlotWithIndependentInstruction() {
    var cost = new TargetCost(CpuTier.Pentium, CostObjective.Speed);
    DecodePlacement.Shape[] shapes = [DecodePlacement.Shape.Primary, DecodePlacement.Shape.Simple,
      DecodePlacement.Shape.Primary, DecodePlacement.Shape.Simple];
    Assert.That(DecodePlacement.PreferSchedule(cost, shapes, (a, b) => a == 0 && b == 1,
      i => i is 0 or 2, [0, 2, 1, 3]), Is.EqualTo(new[] { 0, 3, 2, 1 }));
  }

  private static byte[] Assemble(CpuTier tier, CostObjective objective, bool enabled) {
    var asm = new Assembler { EnableSchedule = enabled, Allow386Jcc = true,
      ScheduleCost = new TargetCost(tier, objective) };
    asm.Mov(Mem.Word(Reg.BP, 2), Reg.AX);
    asm.Mov(Reg.BX, (Imm)0x1111);
    asm.Mov(Mem.Word(Reg.BP, 4), Reg.DX);
    asm.Mov(Reg.CX, (Imm)0x2222);
    asm.Mov(Mem.Word(Reg.BP, 6), Reg.SI);
    asm.Mov(Reg.DI, (Imm)0x3333);
    return asm.ToArray();
  }
}
