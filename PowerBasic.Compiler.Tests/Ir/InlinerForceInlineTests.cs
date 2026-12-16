using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class InlinerForceInlineTests {

  private static IrModule Lower(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);
    return module!;
  }

  [TestCase("", false)]
  [TestCase("NOINLINE", false)]
  [TestCase("FORCEINLINE", true)]
  public void Run_GivenLargeProcedure_WhenSizeOptimized_ThenOnlyForcedCallIsInlined(string hint, bool expected) {
    var source = "DECLARE SUB T(a%)\nx% = 1\nT x%\nPRINT x%\nEND\nSUB T(a%) " + hint + "\n"
      + string.Concat(Enumerable.Repeat("a% = a% + 1\n", 80)) + "END SUB\n";
    var module = Lower(source);
    // Exercise the serialized unit too, so the hint must survive separate compilation.
    module = IrUnitFile.Read(IrUnitFile.Write(module));
    Assert.That(Inliner.Run(module, optimizeForSize: true), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenForcedFunction_WhenProfileIsCold_ThenTheCallIsInlined() {
    var module = Lower("""
      PRINT F%(7)
      END
      FUNCTION F%(BYVAL x%) FORCEINLINE
        F% = x% + 1
      END FUNCTION
      """);
    Assert.That(Inliner.Run(module, callEdgeCount: _ => 0UL), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenForcedRecursiveProcedure_ThenCallsRemain() {
    var module = Lower("""
      DECLARE SUB T(BYVAL n%)
      T 2
      END
      SUB T(BYVAL n%) FORCEINLINE
        IF n% > 0 THEN T n% - 1
      END SUB
      """);
    Assert.That(Inliner.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(Dialect.Pb35, "FORCEINLINE")]
  [TestCase(Dialect.Pb36, "NOINLINE FORCEINLINE")]
  [TestCase(Dialect.Pb36, "FORCEINLINE NOINLINE")]
  public void Parse_GivenUnavailableOrConflictingHint_ThenRejectsHeader(Dialect dialect, string hint) {
    var source = $"SUB T() {hint}\nEND SUB\n";
    Assert.Throws<ParserException>(() => Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect));
  }
}
