using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class CallerCalleeColocationTests {

  [Test]
  public void Link_GivenHotInteriorCall_ThenCalleeEntryIsAdjacentAndReturnContinuationIsPreserved() {
    var unit = CreateUnit();
    var profile = new PostLinkProfile();
    profile.AddCallCount(new("Caller", 1), new("Callee", 0), 100);
    profile.AddEdgeCount(new("Caller", 1), new("Caller", 2), 99);
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var linked = linker.Link(unit);

    var blocks = linked.Fragments.ToDictionary(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId));
    var caller = blocks[new("Caller", 1)];
    var callee = blocks[new("Callee", 0)];
    var continuation = blocks[new("Caller", 2)];
    var callReturn = (int)caller.Offset + 3;
    var callTarget = callReturn + (short)(linked.Code[callReturn - 2] | linked.Code[callReturn - 1] << 8);
    Assert.Multiple(() => {
      Assert.That(caller.Offset + caller.Length, Is.EqualTo(callee.Offset));
      Assert.That(linked.Code[caller.Offset], Is.EqualTo(0xE8));
      Assert.That(callTarget, Is.EqualTo(callee.Offset));
      Assert.That(linked.Code[callReturn], Is.EqualTo(0xEB));
      Assert.That(callReturn + 2 + (sbyte)linked.Code[callReturn + 1], Is.EqualTo(continuation.Offset));
      Assert.That(linked.Code[continuation.Offset], Is.EqualTo(0xC3));
      Assert.That(linked.Code[callee.Offset], Is.EqualTo(0xC3));
      Assert.That(linked.ResolvedExports["Caller"], Is.Zero);
      Assert.That(linked.ResolvedExports["Callee"], Is.EqualTo(callee.Offset));
      Assert.That(callee.Offset, Is.LessThan(baseline.ResolvedExports["Callee"]));
      Assert.That(linked.Fragments.Count, Is.EqualTo(baseline.Fragments.Count));
    });
  }

  [TestCase(0UL, 0UL, false, false)]
  [TestCase(100UL, 101UL, false, false)]
  [TestCase(100UL, 0UL, true, false)]
  [TestCase(100UL, 0UL, false, true)]
  public void Link_GivenIneligibleOrOutweighedCall_ThenOriginalLayoutIsRetained(
      ulong callHeat, ulong cfgHeat, bool stale, bool opaqueGap) {
    var unit = CreateUnit(opaqueGap);
    var profile = new PostLinkProfile();
    profile.AddCallCount(new("Caller", stale ? 0 : 1), new("Callee", 0), callHeat);
    profile.AddEdgeCount(new("Caller", 1), new("Caller", 2), cfgHeat);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var baseline = new Linker().Link(unit);
    var linked = linker.Link(unit);

    Assert.That(linked.Code, Is.EqualTo(baseline.Code));
    Assert.That(linked.ResolvedExports, Is.EqualTo(baseline.ResolvedExports));
  }

  [Test]
  public void Link_GivenRetainedShortBranchWouldOverflow_ThenDeclinesInterproceduralLayout() {
    var unit = CreateUnit();
    // Entry contains a retained short jump to the continuation. Moving a large callee
    // between this instruction and the continuation would exceed the signed-byte range.
    unit.Code = [0xEB, 3, 0xE8, 17, 0, .. unit.Code[4..], .. new byte[128]];
    unit.Fragments.Clear();
    unit.Fragments.Add(new("Caller", 0, 0, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Caller", 1, 2, 3, 3, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Caller", 2, 5, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Caller", 3, 6, 16, 16, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Callee", 0, 22, 129, 129, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Exports[1] = unit.Exports[1] with { CodeOffset = 22 };
    unit.RelativeFixups.Clear();
    unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Jump, 0, 5));
    unit.RelativeFixups.Add(new(2, 3, PbuRelativeFixupKind.Call, 0, 22));
    var profile = new PostLinkProfile();
    profile.AddCallCount(new("Caller", 1), new("Callee", 0), 100);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var baseline = new Linker().Link(unit);
    var linked = linker.Link(unit);

    Assert.That(linked.Code, Is.EqualTo(baseline.Code));
    Assert.That(linked.ResolvedExports, Is.EqualTo(baseline.ResolvedExports));
  }

  [Test]
  public void Link_GivenAnExecutedHotCall_ThenOutputMatchesUnprofiledImageByteForByte() {
    var unit = new PbuFile {
      Name = "OBSERVABLE",
      Code = [
        0x90, 0xE8, 27, 0, // nop; call Callee
        0xB4, 2, 0xB2, 0x42, 0xCD, 0x21, 0xB8, 0, 0x4C, 0xCD, 0x21, // print B; exit
        0xC3, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
        0xB4, 2, 0xB2, 0x41, 0xCD, 0x21, 0xC3, // print A; ret
      ],
    };
    unit.Exports.Add(new("Caller", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("Callee", PbuExportKind.Sub, 0, 31));
    unit.Fragments.Add(new("Caller", 0, 0, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Caller", 1, 1, 3, 3, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Caller", 2, 4, 11, 11, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Caller", 3, 15, 16, 16, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Callee", 0, 31, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 3, PbuRelativeFixupKind.Call, 0, 31));

    var profile = new PostLinkProfile();
    profile.AddCallCount(new("Caller", 1), new("Callee", 0), ulong.MaxValue);
    profile.AddCallCount(new("Caller", 1), new("Callee", 0), 1);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var baseline = new Linker().Link(unit);
    var linked = linker.Link(unit);

    static Cpu8086 Run(LinkedImage image) {
      var writer = new MzExeWriter(image.Code);
      writer.SetStackAfterImage(256);
      return Cpu8086.Run(writer.ToArray());
    }

    var expected = Run(baseline);
    var actual = Run(linked);
    Assert.Multiple(() => {
      Assert.That(profile.CallCounts[new(new("Caller", 1), new("Callee", 0))], Is.EqualTo(ulong.MaxValue));
      Assert.That(linked.Code, Is.Not.EqualTo(baseline.Code));
      Assert.That(expected.Output, Is.EqualTo("AB"));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
    });
  }

  private static PbuFile CreateUnit(bool opaqueGap = false) {
    var target = opaqueGap ? 22u : 21u;
    var unit = new PbuFile { Name = "CALLS", Code = new byte[target + 1] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[1] = 0xE8;
    unit.Code[2] = (byte)(target - 4);
    unit.Code[3] = 0;
    unit.Code[4] = unit.Code[5] = unit.Code[target] = 0xC3;
    unit.Exports.Add(new("Caller", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("Callee", PbuExportKind.Sub, 0, target));
    unit.Fragments.Add(new("Caller", 0, 0, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Caller", 1, 1, 3, 3, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Caller", 2, 4, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Caller", 3, 5, 16, 16, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Callee", 0, target, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 3, PbuRelativeFixupKind.Call, 0, target));
    return unit;
  }
}
