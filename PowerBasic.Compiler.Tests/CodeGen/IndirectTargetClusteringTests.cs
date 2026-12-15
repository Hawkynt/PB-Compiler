using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>O0397 — physical placement of procedure-pointer targets.</summary>
[TestFixture]
public sealed class IndirectTargetClusteringTests {

  private const string Source = """
    DECLARE FUNCTION FirstA(BYVAL n AS LONG) AS LONG
    DECLARE FUNCTION FirstB(BYVAL n AS LONG) AS LONG
    DECLARE FUNCTION SecondA(BYVAL n AS LONG) AS LONG
    DECLARE FUNCTION SecondB(BYVAL n AS LONG) AS LONG
    DIM a AS FUNCTION(LONG) AS LONG
    DIM b AS FUNCTION(LONG) AS LONG
    a = CODEPTR32(FirstA)
    b = CODEPTR32(FirstB)
    PRINT a(10)
    PRINT b(10)
    a = CODEPTR32(SecondA)
    b = CODEPTR32(SecondB)
    PRINT a(10)
    PRINT b(10)
    FUNCTION FirstA(BYVAL n AS LONG) AS LONG
      FirstA = n + 1
    END FUNCTION
    FUNCTION FirstB(BYVAL n AS LONG) AS LONG
      FirstB = n + 2
    END FUNCTION
    FUNCTION SecondA(BYVAL n AS LONG) AS LONG
      SecondA = n + 3
    END FUNCTION
    FUNCTION SecondB(BYVAL n AS LONG) AS LONG
      SecondB = n + 4
    END FUNCTION
    """;

  private static (byte[] Image, string[] Order) Emit(bool optimize, bool profiled = false) {
    var unit = Parser.Parse(Lexer.Tokenize(Source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    if (profiled) {
      var profile = new PostLinkProfile();
      profile.AddBlockCount(new(model.Procedures["SecondA"].Name, 0), 100);
      profile.AddBlockCount(new(model.Procedures["FirstA"].Name, 0), 1);
      generator.PostLinkProfile = profile;
    }
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var order = generator.DescribeImage().Procedures
      .Where(proc => !proc.IsExternal && proc.CodeOffset >= 0)
      .Select(proc => proc.Name.ToUpperInvariant()).ToArray();
    return (image, order);
  }

  [Test]
  public void Emit_GivenInterleavedCallbackTargets_ThenEachVariableGetsItsOwnCluster() {
    Assert.That(Emit(true).Order, Is.EqualTo(new[] { "FIRSTA", "SECONDA", "FIRSTB", "SECONDB" }));
  }

  [Test]
  public void Emit_GivenProfileCounts_ThenHotterTargetComesFirst() {
    Assert.That(Emit(true, profiled: true).Order,
      Is.EqualTo(new[] { "SECONDA", "FIRSTA", "FIRSTB", "SECONDB" }));
  }

  [Test]
  public void Emit_GivenOptimizerDisabled_ThenSourceOrderRemains() {
    Assert.That(Emit(false, profiled: true).Order,
      Is.EqualTo(new[] { "FIRSTA", "FIRSTB", "SECONDA", "SECONDB" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenCallbackReassignment_ThenCallsKeepTheirObservableResults(bool optimize) {
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(Emit(optimize).Image)),
      Is.EqualTo(" 11\n 12\n 13\n 14\n"));
  }
}
