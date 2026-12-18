using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FalseSharingAvoidanceTests {

  [TestCase(8, 64, 64)]
  [TestCase(64, 64, 64)]
  [TestCase(65, 64, 128)]
  [TestCase(8, 128, 128)]
  public void WorkerPayload_GivenCacheGeometry_ThenStrideIsWholeLines(int payload, int line, int stride) {
    var layout = FalseSharingAvoidance.TryCreate(new IrDataLayoutTarget(64, CacheLineBytes: line), payload);
    Assert.That(layout, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(layout!.StrideBytes, Is.EqualTo(stride));
      Assert.That(layout.AlignmentBytes, Is.EqualTo(line));
    });
  }

  [TestCase(64, 8, 0)]
  [TestCase(64, 8, 3)]
  [TestCase(64, 8, 4)]
  [TestCase(64, 0, 64)]
  [TestCase(64, -1, 64)]
  [TestCase(64, int.MaxValue, 64)]
  [TestCase(16, 8, 64)]
  public void InvalidGeometryOrPayload_WhenLayoutRequested_ThenDeclines(int pointerBits, int payload, int line) {
    Assert.That(FalseSharingAvoidance.TryCreate(new IrDataLayoutTarget(pointerBits, CacheLineBytes: line), payload),
      Is.Null);
  }

}
