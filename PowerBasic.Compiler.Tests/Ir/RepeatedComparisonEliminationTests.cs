using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0097: inside <c>IF x &lt; 10 THEN</c> a second <c>x &lt; 10</c> is proven true and <c>x &gt;= 10</c>
/// false, so the standard pipeline keeps only the dominating comparison. A write to <c>x</c> between
/// the tests ends the fact.
/// </summary>
[TestFixture]
public sealed class RepeatedComparisonEliminationTests {

  private static string Source(string betweenTests) => $"""
    SUB Probe(BYVAL x AS INTEGER)
      IF x < 10 THEN
        PRINT "a"
        {betweenTests}
        IF x < 10 THEN PRINT "still small"
        IF x >= 10 THEN PRINT "never"
      END IF
    END SUB
    INPUT n%
    CALL Probe(n%)
    END
    """;

  private static IrModule Lower(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var reason);
    Assert.That(module, Is.Not.Null, reason);
    return module!;
  }

  private static int ComparisonsAgainstTheLimit(IrModule module) =>
    module.Functions.SelectMany(fn => fn.AllInstructions).OfType<IrCmp>()
      .Count(cmp => cmp.Lhs is IrConstantInt { Value: 9 or 10 } || cmp.Rhs is IrConstantInt { Value: 9 or 10 });

  [Test]
  public void Pipeline_GivenTheSameTestNestedInItsOwnArm_ThenOnlyTheDominatingComparisonRemains() {
    var module = Lower(Source(""));
    Assert.That(ComparisonsAgainstTheLimit(module), Is.EqualTo(3), "the lowering spells all three tests");

    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);

    Assert.That(ComparisonsAgainstTheLimit(module), Is.EqualTo(1), IrPrinter.Print(module));
  }

  [Test]
  public void Pipeline_GivenAWriteBetweenTheTests_ThenTheInnerComparisonsSurvive() {
    var module = Lower(Source("x = x + 5"));

    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);

    Assert.That(ComparisonsAgainstTheLimit(module), Is.GreaterThanOrEqualTo(2), IrPrinter.Print(module));
  }
}
