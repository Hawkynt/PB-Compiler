using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class BranchIslandMinimizationTests {

  [TestCase(126, false, false, 2)]
  [TestCase(127, false, true, 2)]
  [TestCase(127, true, false, 4)]
  public void Plan_GivenColdPadding_ThenOnlyNecessaryVeneersRemain(
      int padding, bool needs386, bool movesTarget, int expectedLength) {
    var unit = CreateUnit(1, padding, needs386);
    var baseline = PostLinkLayoutRewriter.Rewrite(unit,
      new Dictionary<string, IReadOnlyList<int>> { ["Work"] = [0, 2, 3, 1] });

    var plan = PostLinkLayoutPlanner.Plan(unit, CreateProfile());
    var rewritten = PostLinkLayoutRewriter.Rewrite(unit, plan);
    var branch = rewritten.RelativeFixups.Single();
    var target = rewritten.Fragments.Single(fragment => fragment.BlockId == 1);

    Assert.Multiple(() => {
      Assert.That(plan["Work"], Is.EqualTo(movesTarget ? new[] { 0, 2, 1, 3 } : new[] { 0, 2, 3, 1 }));
      Assert.That(branch.EncodedLength, Is.EqualTo(expectedLength));
      Assert.That(branch.TargetOffset, Is.EqualTo(target.Offset));
      Assert.That(branch.Condition, Is.EqualTo((byte)Condition.Equal));
      Assert.That(rewritten.Exports.Single().CodeOffset, Is.Zero);
      Assert.That(rewritten.Code.Length, Is.EqualTo(baseline.Code.Length - (movesTarget ? 3 : 0)));
      Assert.That(rewritten.Code[checked((int)target.Offset)], Is.EqualTo(0xC3));
      if (movesTarget)
        Assert.That(rewritten.Code[..3], Is.EqualTo(new byte[] { 0x90, 0x74, 0x01 }));
    });
  }

  [Test]
  public void Plan_GivenLargeHotSuccessor_ThenUnavoidableVeneerRemains() {
    var unit = CreateUnit(128, 1, false);

    var plan = PostLinkLayoutPlanner.Plan(unit, CreateProfile());
    var rewritten = PostLinkLayoutRewriter.Rewrite(unit, plan);

    Assert.Multiple(() => {
      Assert.That(plan["Work"], Is.EqualTo(new[] { 0, 2, 3, 1 }));
      Assert.That(rewritten.Code[..6], Is.EqualTo(new byte[] { 0x90, 0x75, 0x03, 0xE9, 0x81, 0x00 }));
      Assert.That(rewritten.RelativeFixups.Single().TargetOffset,
        Is.EqualTo(rewritten.Fragments.Single(fragment => fragment.BlockId == 1).Offset));
    });
  }

  [Test]
  public void Plan_GivenRetainedShortJumpAtNegativeBoundary_ThenRejectsUnsafeVeneerRemoval() {
    var unit = CreateUnit(1, 127, false);
    unit.Code[^2] = 0xEB;
    unit.Code[^1] = 0x80;
    unit.RelativeFixups.Add(new((uint)(unit.Code.Length - 2), 2, PbuRelativeFixupKind.Jump, 0, 4));

    var plan = PostLinkLayoutPlanner.Plan(unit, CreateProfile());
    var rewritten = PostLinkLayoutRewriter.Rewrite(unit, plan);
    var retained = rewritten.RelativeFixups.Single(fixup => fixup.Kind == PbuRelativeFixupKind.Jump);

    Assert.Multiple(() => {
      Assert.That(plan["Work"], Is.EqualTo(new[] { 0, 2, 3, 1 }));
      Assert.That(rewritten.RelativeFixups.Single(fixup => fixup.Kind == PbuRelativeFixupKind.Conditional)
        .EncodedLength, Is.EqualTo(5));
      Assert.That(retained.TargetOffset, Is.EqualTo(rewritten.Fragments.Single(fragment => fragment.BlockId == 2).Offset));
      Assert.That(rewritten.Code[checked((int)retained.InstructionOffset + 1)], Is.EqualTo(0x80));
    });
  }

  private static PostLinkProfile CreateProfile() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), 100);
    profile.AddBlockCount(new("Work", 3), 10);
    return profile;
  }

  private static PbuFile CreateUnit(int hotLength, int padding, bool needs386) {
    var unit = new PbuFile {
      Name = "ISLAND",
      CpuFlags = needs386 ? PbuCpuFlags.Needs386 : PbuCpuFlags.None,
      Code = new byte[4 + hotLength + padding],
    };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[1] = 0x75;
    unit.Code[2] = 0x01;
    unit.Code[3] = 0xC3;
    unit.Code[3 + hotLength] = 0xC3;
    unit.Code[^1] = 0xC3;
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      1, 2, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 4, (uint)hotLength, (uint)hotLength,
      PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 3, (uint)(4 + hotLength), (uint)padding, (uint)padding,
      PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.NotEqual, 4));
    return unit;
  }
}
