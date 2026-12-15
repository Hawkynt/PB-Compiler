using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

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

  private static SemanticModel Bind(string source, Dialect dialect) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static (byte[] Image, string[] Order) Emit(bool optimize, bool profiled = false) {
    var model = Bind(Source, Dialect.Pb36);
    var generator = new CodeGenerator(model) { Optimize = optimize };
    if (profiled) {
      var profile = new PostLinkProfile();
      profile.AddBlockCount(new(model.Procedures["SecondA"].Name, 0), 100);
      profile.AddBlockCount(new(model.Procedures["FirstA"].Name, 0), 1);
      generator.PostLinkProfile = profile;
    }
    return Emit(generator);
  }

  private static (byte[] Image, string[] Order) Emit(CodeGenerator generator) {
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
    Assert.That(DosBoxRunner.Normalize(Cpu8086.Run(Emit(optimize).Image).Output),
      Is.EqualTo(" 11\n 12\n 13\n 14\n"));
  }

  [Test]
  public void Plan_GivenOverlappingGroupsAndAnAbsentTarget_ThenOnlySurvivingMembersAppearOnce() {
    var model = Bind(Source.Replace("b = CODEPTR32(SecondB)",
      "b = CODEPTR32(SecondA)\nb = CODEPTR32(SecondB)"), Dialect.Pb36);
    var plan = new IndirectTargetClustering(model, null);
    var survivors = model.ProcedureList.Where(proc =>
      !proc.Name.Equals("SecondA", StringComparison.OrdinalIgnoreCase));

    Assert.That(plan.Order(survivors).Select(proc => proc.Name.ToUpperInvariant()),
      Is.EqualTo(new[] { "FIRSTA", "FIRSTB", "SECONDB" }));
  }

  [TestCase(Dialect.Pb32, false)]
  [TestCase(Dialect.Pb32, true)]
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Execute_GivenTwoCodePointerTables_ThenEachTableCallsItsOwnTargets(Dialect dialect, bool optimize) {
    const string source = """
      DECLARE SUB FirstA()
      DECLARE SUB FirstB()
      DECLARE SUB SecondA()
      DECLARE SUB SecondB()
      DIM a(0 TO 1) AS DWORD
      DIM b(0 TO 1) AS DWORD
      DIM p AS DWORD
      a(0) = CODEPTR32(FirstA)
      b(0) = CODEPTR32(FirstB)
      a(1) = CODEPTR32(SecondA)
      b(1) = CODEPTR32(SecondB)
      p = a(0)
      CALL DWORD p BDECL()
      p = b(0)
      CALL DWORD p BDECL()
      p = a(1)
      CALL DWORD p BDECL()
      p = b(1)
      CALL DWORD p BDECL()
      END
      SUB FirstA()
        PRINT "A1"
      END SUB
      SUB FirstB()
        PRINT "B1"
      END SUB
      SUB SecondA()
        PRINT "A2"
      END SUB
      SUB SecondB()
        PRINT "B2"
      END SUB
      """;
    var result = Emit(new CodeGenerator(Bind(source, dialect)) { Optimize = optimize });
    Assert.That(result.Order, Is.EqualTo(optimize
      ? new[] { "FIRSTA", "SECONDA", "FIRSTB", "SECONDB" }
      : new[] { "FIRSTA", "FIRSTB", "SECONDA", "SECONDB" }));
    // The smoke tier has no DOSBox installation; use the in-process execution oracle.
    var output = Cpu8086.Run(result.Image).Output;
    Assert.That(DosBoxRunner.Normalize(output), Is.EqualTo("A1\nB1\nA2\nB2\n"));
  }
}
