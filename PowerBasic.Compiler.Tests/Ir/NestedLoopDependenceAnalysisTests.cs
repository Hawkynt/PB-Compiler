using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class NestedLoopDependenceAnalysisTests {

  [TestCase(true)]
  [TestCase(false)]
  public void MayOverlap_GivenSmallRectangularDomains_MatchesOrConservativelyBoundsEnumeration(bool equalStrides) {
    long[] trips = [3, 2, 4];
    var points = (from i in Enumerable.Range(0, 3)
                  from j in Enumerable.Range(0, 2)
                  from k in Enumerable.Range(0, 4)
                  select new long[] { i, j, k }).ToArray();
    IrDependenceDirection?[] choices = [null, IrDependenceDirection.Less,
      IrDependenceDirection.Equal, IrDependenceDirection.Greater];

    foreach (var a in choices)
      foreach (var b in choices)
        foreach (var c in choices)
          for (var offset = -5; offset <= 5; ++offset) {
            IrDependenceDirection?[] directions = [a, b, c];
            var first = new IrNestedAffineAddress([1, -4, 12], 0, 2);
            var second = new IrNestedAffineAddress(equalStrides ? [1, -4, 12] : [2, 3, -8], offset, 3);
            var actual = IrNestedLoopDependenceAnalysis.MayOverlap(first, second, trips, directions);
            var expected = points.Any(p => points.Any(q => {
              for (var d = 0; d < directions.Length; ++d)
                if (directions[d] is { } direction && direction != Compare(p[d], q[d]))
                  return false;
              var x = first.Constant + first.Strides.Zip(p, (stride, i) => stride * i).Sum();
              var y = second.Constant + second.Strides.Zip(q, (stride, i) => stride * i).Sum();
              return x < y + second.Bytes && y < x + first.Bytes;
            }));
            if (equalStrides || expected)
              Assert.That(actual, Is.EqualTo(expected), $"vector {a}/{b}/{c}, offset {offset}");
          }
  }

  private static IrDependenceDirection Compare(long p, long q)
    => p < q ? IrDependenceDirection.Less : p > q ? IrDependenceDirection.Greater : IrDependenceDirection.Equal;
}
