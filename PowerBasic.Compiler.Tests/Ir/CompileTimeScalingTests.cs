using System.Diagnostics;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// The middle end on shapes ordinary programs grow large: a long chain of IFs, a loop header carrying
/// a phi per enclosing loop, loops nested hundreds deep. Each pass named here walked the graph or
/// compared the phis once per block or per phi, which made those programs take minutes. The faster
/// forms must decide exactly what the walks decided - the equivalence tests pin that, the timed ones
/// that the quadratic walk does not come back.
/// </summary>
[TestFixture]
public sealed class CompileTimeScalingTests {

  private static void Within(TimeSpan budget, Action action, string what) {
    var watch = Stopwatch.StartNew();
    action();
    Assert.That(watch.Elapsed, Is.LessThan(budget), what);
  }

  [Test]
  public void DropOperandUses_GivenAUserTwiceAmongOthers_ThenTheOthersKeepTheirOrder() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var first = new IrBinary(IrBinaryOp.Add, x, IrBuilder.ConstI32(1));
    var twice = new IrBinary(IrBinaryOp.Mul, x, x);
    var last = new IrBinary(IrBinaryOp.Sub, x, IrBuilder.ConstI32(1));

    twice.DropOperandUses();

    Assert.That(x.Users, Is.EqualTo(new IrInstruction[] { first, last }));
  }

  [Test, Category("Performance")]
  public void DropOperandUses_GivenAValueWithManyUsers_ThenDroppingTheNewestIsCheap() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var users = Enumerable.Range(0, 100_000).Select(i => new IrBinary(IrBinaryOp.Add, x, IrBuilder.ConstI32(i))).ToList();
    Within(TimeSpan.FromSeconds(20), () => {
      for (var i = users.Count - 1; i >= 0; --i)
        users[i].DropOperandUses();
    }, "dropping 100000 uses newest first");
    Assert.That(x.HasNoUsers, Is.True);
  }
}
