using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class PackedLaneAllocatorTests {

  private static readonly int[] _lanes = [0, 1, 2, 3, 4, 5, 6, 7];

  [TestCase(true)]
  [TestCase(false)]
  public void Allocate_GivenMatchingDeadFirstOperand_ThenReusesItsRegister(bool destructive) {
    var plan = PackedLaneAllocator.Allocate(new(Reg.XMM0, _lanes, true),
      new(Reg.XMM1, _lanes, false), _lanes, Reg.XMM2, destructive, false);
    Assert.That(plan, Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM0, Reg.XMM0, Reg.XMM1, false)));
  }

  [Test]
  public void Allocate_GivenPermutedLayout_ThenRefusesToMixLogicalLanes() {
    int[] reversed = [7, 6, 5, 4, 3, 2, 1, 0];
    Assert.That(PackedLaneAllocator.Allocate(new(Reg.XMM0, _lanes, true),
      new(Reg.XMM1, reversed, true), _lanes, Reg.XMM2, true, true), Is.Null);
    Assert.That(PackedLaneAllocator.Allocate(new(Reg.XMM0, reversed, true),
      new(Reg.XMM1, reversed, true), reversed, Reg.XMM2, true, true),
      Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM0, Reg.XMM0, Reg.XMM1, false)));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Allocate_GivenLiveOperands_ThenOnlyLegacyNeedsCopy(bool destructive) {
    var plan = PackedLaneAllocator.Allocate(new(Reg.XMM0, _lanes, false),
      new(Reg.XMM1, _lanes, false), _lanes, Reg.XMM2, destructive, false);
    Assert.That(plan, Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM2, Reg.XMM0, Reg.XMM1, destructive)));
  }

  [Test]
  public void Allocate_GivenDeadSecondOperand_ThenRespectsOperandOrder() {
    PackedLaneAllocator.Operand left = new(Reg.XMM0, _lanes, false);
    PackedLaneAllocator.Operand right = new(Reg.XMM1, _lanes, true);
    Assert.Multiple(() => {
      Assert.That(PackedLaneAllocator.Allocate(left, right, _lanes, null, true, false), Is.Null);
      Assert.That(PackedLaneAllocator.Allocate(left, right, _lanes, null, true, true),
        Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM1, Reg.XMM1, Reg.XMM0, false)));
      Assert.That(PackedLaneAllocator.Allocate(left, right, _lanes, null, false, false),
        Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM1, Reg.XMM0, Reg.XMM1, false)));
    });
  }

  [Test]
  public void Allocate_GivenLiveRegisterOrWrongWidth_ThenDoesNotOverwriteIt() {
    PackedLaneAllocator.Operand left = new(Reg.XMM0, _lanes, true);
    PackedLaneAllocator.Operand right = new(Reg.XMM0, _lanes, false);
    Assert.Multiple(() => {
      Assert.That(PackedLaneAllocator.Allocate(left, right, _lanes, Reg.XMM0, true, true), Is.Null);
      Assert.That(PackedLaneAllocator.Allocate(left, right, _lanes, Reg.YMM1, false, true), Is.Null);
      Assert.That(PackedLaneAllocator.Allocate(left, new(null, _lanes, true), _lanes, null, true, false),
        Is.EqualTo(new PackedLaneAllocator.Plan(Reg.XMM0, Reg.XMM0, null, false)));
    });
  }
}
