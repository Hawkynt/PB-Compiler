using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #929: a value-context <c>&lt;</c> or <c>&gt;</c> with a NaN on the right. The x86-16 back end
/// compares in source order and reads C0/C3, which an unordered <c>FCOM</c> sets both, so with a NaN
/// <c>&lt;</c> and <c>=</c> answer true and <c>&gt;</c> and <c>&lt;&gt;</c> false - the answers genuine
/// PBC 3.50 gives. Canonicalizing a constant left operand to the right mirrored <c>o &lt; n</c> into
/// <c>n &gt; o</c>, which is only an identity under IEEE rules, and turned both answers round.
/// </summary>
[TestFixture]
public sealed class NanCompareOperandOrderTests {

  // The first line is the issue's program: genuine PBC 3.50 in DOSBox prints -1 0 -1 0 -1 -1 0 0 for it.
  // The second line was not put to the oracle; it holds the same source-order rule with a left operand
  // read at run time and with a literal one.
  private const string _SOURCE = """
    DIM n AS DOUBLE, o AS DOUBLE, v AS DOUBLE
    n = CVD(CHR$(0, 0, 0, 0, 0, 0, 248, 127))
    o = 2.5
    PRINT (n < 1); (n > 1); (n = n); (n <> n); (o < n); (o = n); (o <> n); (o > n)
    v = VAL("2.5")
    PRINT (v < n); (v > n); (2.5 < n); (2.5 > n)
    """;

  private const string _EXPECTED = "-1  0 -1  0 -1 -1  0  0 \n-1  0 -1  0 \n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compare_GivenANanOnTheRight_ThenAnswersInSourceOrder(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_SOURCE, dialect, optimize);
    // exact: the default double-based x87 model answers this NaN as an ordinary number
    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).Output.Replace("\r", ""), Is.EqualTo(_EXPECTED));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(_EXPECTED)));
  }

  [TestCase(IrCmpPred.Folt)]
  [TestCase(IrCmpPred.Fole)]
  [TestCase(IrCmpPred.Fogt)]
  [TestCase(IrCmpPred.Foge)]
  public void InstCombine_GivenAConstantLeftOfAFloatOrder_ThenKeepsTheOperandOrder(IrCmpPred pred) {
    var value = new IrArgument(IrType.F64, 0, "value");
    var fn = new IrFunction("f", IrType.I1, [value]);
    var entry = fn.CreateBlock("entry");
    var constant = new IrConstantFloat(IrType.F64, 2.5);
    var cmp = entry.Append(new IrCmp(pred, constant, value));
    entry.Append(new IrRet(cmp));

    InstCombine.Run(fn);

    var kept = ((IrRet)entry.Terminator!).Value as IrCmp;
    Assert.That(kept, Is.Not.Null);
    Assert.That(kept!.Pred, Is.EqualTo(pred));
    Assert.That(kept.Lhs, Is.SameAs(constant));
    Assert.That(kept.Rhs, Is.SameAs(value));
  }

  [Test]
  public void InstCombine_GivenAConstantLeftOfAnIntegerOrder_ThenStillMovesItRight() {
    var value = new IrArgument(IrType.I16, 0, "value");
    var fn = new IrFunction("f", IrType.I1, [value]);
    var entry = fn.CreateBlock("entry");
    entry.Append(new IrRet(entry.Append(new IrCmp(IrCmpPred.Slt, new IrConstantInt(IrType.I16, 3), value))));

    InstCombine.Run(fn);

    var swapped = ((IrRet)entry.Terminator!).Value as IrCmp;
    Assert.That(swapped, Is.Not.Null);
    Assert.That(swapped!.Pred, Is.EqualTo(IrCmpPred.Sgt));
    Assert.That(swapped.Lhs, Is.SameAs(value));
  }
}
