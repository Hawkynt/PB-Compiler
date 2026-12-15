using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class DecodeWidthScheduleTests {
  [TestCase(CpuTier.I8086, CostObjective.Speed)]
  [TestCase(CpuTier.I80286, CostObjective.Speed)]
  [TestCase(CpuTier.I80386, CostObjective.Speed)]
  [TestCase(CpuTier.I80486, CostObjective.Speed)]
  [TestCase(CpuTier.Pentium, CostObjective.Size)]
  [TestCase(CpuTier.P6, CostObjective.Balanced)]
  public void RunSchedule_GivenNonSuperscalarSpeedCost_ThenKeepsLegacyOrder(CpuTier tier, CostObjective objective) {
    Assert.That(Assemble(tier, objective, true), Is.EqualTo(new byte[] {
      0x89, 0x46, 2, 0x89, 0x56, 4, 0x89, 0x76, 6,
      0xBB, 0x11, 0x11, 0xB9, 0x22, 0x22, 0xBF, 0x33, 0x33,
    }));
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
