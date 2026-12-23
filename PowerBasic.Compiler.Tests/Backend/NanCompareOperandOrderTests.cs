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
/// <c>n &gt; o</c>, which is only an identity under IEEE rules, and turned both answers round. As a
/// statement condition genuine PB answers the same <c>o &lt; n</c> false, so a branch asks the mirrored
/// question, which an unordered compare answers false.
/// </summary>
[TestFixture]
public sealed class NanCompareOperandOrderTests {

  // The issue's program (its owner's comment), with the console in place of RESULT.TXT. Genuine PBC 3.50
  // in DOSBox prints the eight values -1 0 -1 0 -1 -1 0 0 and takes the ELSE arm of the IF.
  private const string _ISSUE = """
    DIM n AS DOUBLE, o AS DOUBLE
    n = CVD(CHR$(0, 0, 0, 0, 0, 0, 248, 127))
    o = 2.5
    PRINT (n < 1); (n > 1); (n = n); (n <> n); (o < n); (o = n); (o <> n); (o > n)
    IF o < n THEN PRINT "lt" ELSE PRINT "nlt"
    """;

  private const string _GENUINE = "-1  0 -1  0 -1 -1  0  0 \nnlt\n";

  // The same with o read at run time, so no constant folding or operand canonicalization can decide it.
  private static readonly string _RUNTIME = _ISSUE.Replace("o = 2.5", "o = VAL(\"2.5\")");

  // Not put to the oracle: the branch forms of <= > >= and a literal left operand, which follow the
  // model extrapolated from the one genuine IF (an unordered order is false as a statement condition).
  private const string _EXTRAPOLATED = """
    DIM n AS DOUBLE, o AS DOUBLE
    n = CVD(CHR$(0, 0, 0, 0, 0, 0, 248, 127))
    o = VAL("2.5")
    IF o <= n THEN PRINT "le" ELSE PRINT "nle"
    IF o > n THEN PRINT "gt" ELSE PRINT "ngt"
    IF o >= n THEN PRINT "ge" ELSE PRINT "nge"
    IF n < o THEN PRINT "lt" ELSE PRINT "nlt"
    IF 2.5 < n THEN PRINT "lt" ELSE PRINT "nlt"
    DO WHILE o < n
      PRINT "loop": EXIT DO
    LOOP
    PRINT (2.5 < n); (2.5 > n); (o <= n); (o >= n)
    """;

  private const string _EXTRAPOLATED_EXPECTED = "nle\nngt\nnge\nnlt\nnlt\n-1  0 -1  0 \n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compare_GivenTheIssueProgram_ThenPrintsTheGenuineRow(Dialect dialect, bool optimize)
    => AssertRuns(_ISSUE, dialect, optimize, _GENUINE);

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compare_GivenALeftOperandReadAtRunTime_ThenPrintsTheGenuineRow(Dialect dialect, bool optimize)
    => AssertRuns(_RUNTIME, dialect, optimize, _GENUINE);

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compare_GivenTheOtherOrdersAsConditions_ThenAnUnorderedOneIsFalse(Dialect dialect, bool optimize)
    => AssertRuns(_EXTRAPOLATED, dialect, optimize, _EXTRAPOLATED_EXPECTED);

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    // exact: the default double-based x87 model answers this NaN as an ordinary number
    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).Output.Replace("\r", ""), Is.EqualTo(expected));
    // classic DOSBox (CI, PBC_TEST_REDUCED_FPU) computes x87 in host doubles and answers an unordered
    // compare by IEEE rules, not as a real x87's C0/C3 do; the emulator run above stays exact there
    if (Environment.GetEnvironmentVariable("PBC_TEST_REDUCED_FPU") is not null)
      return;
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(expected)));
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
