using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ModuloSchedulerTests {
  private static readonly ModuloResourceModel _wide = new(3, 1, 1, 1);

  [Test]
  public void Schedule_GivenPipelinedChain_ThenIterationsOverlap() {
    ModuloOperation[] operations = [
      new(ModuloResource.Memory, 3, 1),
      new(ModuloResource.Multiply, 4, 1),
      new(ModuloResource.Integer, 1, 1),
    ];
    ModuloDependency[] dependencies = [new(0, 1, 3, 0), new(1, 2, 4, 0)];
    var plan = ModuloScheduler.TrySchedule(operations, dependencies, _wide, 8);
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.InitiationInterval, Is.EqualTo(1));
    Assert.That(plan.CycleOffsets, Is.EqualTo(new[] { 0, 3, 7 }));
    Assert.That(plan.ValueVersions, Is.EqualTo(new[] { 4, 5, 0 }));
  }

  [Test]
  public void Schedule_GivenMultiEdgeRecurrence_ThenItsCycleBoundsII() {
    ModuloOperation[] operations = [new(ModuloResource.Integer, 2, 1), new(ModuloResource.Multiply, 3, 1)];
    ModuloDependency[] dependencies = [new(0, 1, 2, 0), new(1, 0, 3, 1)];
    var plan = ModuloScheduler.TrySchedule(operations, dependencies, _wide, 5);
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.InitiationInterval, Is.EqualTo(5));
    Assert.That(plan.CycleOffsets[1] - plan.CycleOffsets[0], Is.EqualTo(2));
    Assert.That(ModuloScheduler.TrySchedule(operations, dependencies, _wide, 4), Is.Null);
  }

  [Test]
  public void Schedule_GivenSelfRecurrenceWithDistanceTwo_ThenRoundsUp() {
    ModuloOperation[] operations = [new(ModuloResource.Multiply, 5, 1)];
    var plan = ModuloScheduler.TrySchedule(operations, [new(0, 0, 5, 2)], _wide, 3);
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.InitiationInterval, Is.EqualTo(3));
    Assert.That(plan.ValueVersions[0], Is.EqualTo(3));
  }

  [Test]
  public void Schedule_GivenNonPipelinedOperations_ThenReservationsDoNotCollide() {
    ModuloOperation[] operations = [
      new(ModuloResource.Multiply, 3, 3), new(ModuloResource.Multiply, 3, 3),
    ];
    var plan = ModuloScheduler.TrySchedule(operations, [], _wide, 6);
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.InitiationInterval, Is.EqualTo(6));
    var occupied = new int[6];
    foreach (var cycle in plan.CycleOffsets)
      for (var offset = 0; offset < 3; ++offset)
        ++occupied[(cycle + offset) % 6];
    Assert.That(occupied, Is.All.EqualTo(1));
    Assert.That(ModuloScheduler.TrySchedule(operations, [], _wide, 5), Is.Null);
  }

  [Test]
  public void Schedule_GivenPhaseConflictAtResourceLowerBound_ThenTriesNextII() {
    ModuloOperation[] operations = [new(ModuloResource.Integer, 2, 1), new(ModuloResource.Integer, 1, 1)];
    ModuloDependency[] dependencies = [new(0, 1, 2, 0), new(1, 0, 0, 1, false)];
    var plan = ModuloScheduler.TrySchedule(operations, dependencies, _wide, 3);
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.InitiationInterval, Is.EqualTo(3));
    Assert.That(plan.ValueVersions[1], Is.Zero);
  }

  [Test]
  public void Schedule_GivenImpossibleSameIterationCycle_ThenDeclines() {
    ModuloOperation[] operations = [new(ModuloResource.Integer, 1, 1)];
    Assert.That(ModuloScheduler.TrySchedule(operations, [new(0, 0, 1, 0)], _wide, 10), Is.Null);
  }

  [Test]
  public void Schedule_GivenMalformedGraph_ThenRejectsIt() {
    ModuloOperation[] operations = [new(ModuloResource.Integer, 1, 1)];
    Assert.Throws<ArgumentOutOfRangeException>(() =>
      ModuloScheduler.TrySchedule(operations, [new(0, 1, 1, 0)], _wide, 8));
    Assert.Throws<ArgumentOutOfRangeException>(() =>
      ModuloScheduler.TrySchedule(operations, [], _wide, 0));
  }

  [Test]
  public void Schedule_GivenDifferentTargets_ThenUsesTargetCosts() {
    var early = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var late = new TargetCost(CpuTier.P6, CostObjective.Speed);
    var earlyMultiply = ModuloOperation.For(ModuloResource.Multiply, early);
    var lateMultiply = ModuloOperation.For(ModuloResource.Multiply, late);
    Assert.That(earlyMultiply.Latency, Is.EqualTo(early.Mul16Cycles));
    Assert.That(lateMultiply.Latency, Is.EqualTo(late.Mul16Cycles));
    Assert.That(earlyMultiply.Occupancy, Is.GreaterThan(lateMultiply.Occupancy));
    Assert.That(ModuloResourceModel.For(early).IssueWidth, Is.LessThan(ModuloResourceModel.For(late).IssueWidth));
  }
}
