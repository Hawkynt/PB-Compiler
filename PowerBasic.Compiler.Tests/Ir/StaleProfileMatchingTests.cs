using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StaleProfileMatchingTests {

  [Test]
  public void Ingest_GivenAnUnrelatedProcedureEdit_ThenOnlyMatchingObservationsSurvive() {
    var old = new IrModule("old");
    var worker = old.AddFunction(new IrFunction("worker", IrType.Void));
    worker.CreateBlock("entry").Append(new IrRet());
    var main = old.AddFunction(new IrFunction("main", IrType.Void));
    var entry = main.CreateBlock("entry");
    var exit = main.CreateBlock("exit");
    var call = entry.Append(new IrCall(IrType.Void, worker, []));
    entry.Append(new IrBr(exit));
    exit.Append(new IrRet());
    var removed = old.AddFunction(new IrFunction("removed", IrType.Void));
    removed.CreateBlock("entry").Append(new IrRet());

    var profile = IrProfile.CreateFor(old);
    profile.RecordBlock(entry, 20);
    profile.RecordBlock(exit, 0);
    profile.RecordEdge(entry, exit, 20);
    profile.RecordCall(call, 20);
    profile.RecordBlock(worker.Entry!, 20);
    profile.RecordBlock(removed.Entry!, 7);
    using var stream = new MemoryStream();
    profile.Save(stream);
    stream.Position = 0;
    var loaded = IrProfile.Load(stream);

    var current = new IrModule("new");
    var changed = current.AddFunction(new IrFunction("worker", IrType.Void));
    var changedEntry = changed.CreateBlock("entry");
    var changedExit = changed.CreateBlock("exit");
    changedEntry.Append(new IrBr(changedExit));
    changedExit.Append(new IrRet());
    var nextMain = current.AddFunction(new IrFunction("main", IrType.Void));
    var nextEntry = nextMain.CreateBlock("entry");
    var nextExit = nextMain.CreateBlock("exit");
    var nextCall = nextEntry.Append(new IrCall(IrType.Void, changed, []));
    nextEntry.Append(new IrBr(nextExit));
    nextExit.Append(new IrRet());

    var report = current.UseProfile(loaded);
    var matched = current.Profile!;

    Assert.Multiple(() => {
      Assert.That(matched.BlockCounts[new("main", nextEntry.ProfileId!.Value)], Is.EqualTo(20));
      Assert.That(matched.BlockCounts[new("main", nextExit.ProfileId!.Value)], Is.Zero);
      Assert.That(matched.GetEdgeCount(nextEntry, nextExit), Is.EqualTo(20));
      Assert.That(matched.GetCallCount(nextCall), Is.EqualTo(20));
      Assert.That(matched.BlockCounts.ContainsKey(new("worker", changedEntry.ProfileId!.Value)), Is.False);
      Assert.That(matched.BlockCounts.Count, Is.EqualTo(2));
      Assert.That(report.MatchedBlocks, Is.EqualTo(2));
      Assert.That(report.DiscardedBlocks, Is.EqualTo(2));
      Assert.That(report.UnprofiledBlocks, Is.EqualTo(2));
      Assert.That(report.MatchedEdges, Is.EqualTo(1));
      Assert.That(report.MatchedCalls, Is.EqualTo(1));
      Assert.That(loaded.BlockCounts.Count, Is.EqualTo(4));
    });
  }

  [Test]
  public void Ingest_GivenChangedCallSiteAndReusedBlockId_ThenNoStaleCountsAreAttached() {
    var old = new IrModule("old");
    var callee = old.AddFunction(new IrFunction("callee", IrType.Void));
    var caller = old.AddFunction(new IrFunction("caller", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var call = entry.Append(new IrCall(IrType.Void, callee, []));
    entry.Append(new IrRet());
    var profile = IrProfile.CreateFor(old);
    profile.RecordBlock(entry, 100);
    profile.RecordCall(call, 100);

    var current = new IrModule("new");
    var replacement = current.AddFunction(new IrFunction("other", IrType.Void));
    var next = current.AddFunction(new IrFunction("caller", IrType.Void));
    var nextEntry = next.CreateBlock("entry");
    nextEntry.Append(new IrCall(IrType.Void, replacement, []));
    nextEntry.Append(new IrRet());

    var report = current.UseProfile(profile);

    Assert.Multiple(() => {
      Assert.That(current.Profile!.BlockCounts, Is.Empty);
      Assert.That(current.Profile!.CallCounts, Is.Empty);
      Assert.That(report.DiscardedBlocks, Is.EqualTo(1));
      Assert.That(report.DiscardedCalls, Is.EqualTo(1));
      Assert.That(report.UnprofiledBlocks, Is.EqualTo(1));
    });
  }

  [Test]
  public void Ingest_GivenLegacyCountsWithoutStructure_ThenCrossBuildIdentityIsUnknown() {
    var current = new IrModule("new");
    var main = current.AddFunction(new IrFunction("main", IrType.Void));
    var entry = main.CreateBlock("entry");
    entry.Append(new IrRet());
    var profile = new IrProfile();
    profile.RecordBlock(entry, 0);

    var report = current.UseProfile(profile);

    Assert.Multiple(() => {
      Assert.That(current.Profile!.BlockCounts, Is.Empty);
      Assert.That(report.DiscardedBlocks, Is.EqualTo(1));
      Assert.That(report.UnprofiledBlocks, Is.EqualTo(1));
    });
  }
}
