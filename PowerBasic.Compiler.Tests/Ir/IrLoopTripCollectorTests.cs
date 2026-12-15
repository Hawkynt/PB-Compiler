using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IrLoopTripCollectorTests {

  [Test]
  public void GivenNestedInvocations_WhenObserved_ThenRecordsCompletedCountsIndependently() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("nested", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var outer = function.CreateBlock("outer");
    var inner = function.CreateBlock("inner");
    var body = function.CreateBlock("body");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(outer));
    outer.Append(new IrCondBr(condition, inner, exit));
    inner.Append(new IrCondBr(condition, body, latch));
    body.Append(new IrBr(inner));
    latch.Append(new IrBr(outer));
    exit.Append(new IrRet());
    var profile = new IrProfile();
    var collector = new IrLoopTripCollector(function, profile);

    // One outer activation, with inner trip counts two and zero.
    collector.ObserveEdge(entry, outer);
    collector.ObserveEdge(outer, inner);
    collector.ObserveEdge(inner, body);
    collector.ObserveEdge(body, inner);
    collector.ObserveEdge(inner, body);
    collector.ObserveEdge(body, inner);
    collector.ObserveEdge(inner, latch);
    collector.ObserveEdge(latch, outer);
    collector.ObserveEdge(outer, inner);
    collector.ObserveEdge(inner, latch);
    collector.ObserveEdge(latch, outer);
    collector.ObserveEdge(outer, exit);

    Assert.That(profile.TryGetLoopTrips(outer, out var outerTrips), Is.True);
    Assert.That(outerTrips.Histogram[2], Is.EqualTo(1));
    Assert.That(profile.TryGetLoopTrips(inner, out var innerTrips), Is.True);
    Assert.That(innerTrips.Histogram[2], Is.EqualTo(1));
    Assert.That(innerTrips.Histogram[0], Is.EqualTo(1));
  }

  [Test]
  public void GivenIncompleteInvocation_WhenTraceIsReset_ThenItIsNotRecorded() {
    var condition = new IrArgument(IrType.I1, 0);
    var function = new IrFunction("loop", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(header));
    header.Append(new IrCondBr(condition, body, exit));
    body.Append(new IrBr(header));
    exit.Append(new IrRet());
    var profile = new IrProfile();
    var collector = new IrLoopTripCollector(function, profile);
    collector.ObserveEdge(entry, header);
    collector.ObserveEdge(header, body);
    collector.ObserveEdge(body, header);
    collector.Reset();

    Assert.That(profile.TryGetLoopTrips(header, out _), Is.False);
    collector.ObserveEdge(entry, header);
    collector.ObserveEdge(header, exit);
    Assert.That(profile.TryGetLoopTrips(header, out var histogram), Is.True);
    Assert.That(histogram.TotalSamples, Is.EqualTo(1));
    Assert.That(histogram.Histogram[0], Is.EqualTo(1));
  }
}
