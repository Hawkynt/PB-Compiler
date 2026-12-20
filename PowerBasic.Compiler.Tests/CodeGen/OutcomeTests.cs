using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class OutcomeTests {
  private static SemanticModel Bind(string source, Dialect dialect = Dialect.Pb36)
    => Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect), dialect);

  [Test]
  public void Bind_GivenOutcomeTypes_WhenDeclared_ThenPayloadTypesDetermineIdentity() {
    var model = Bind("DIM a AS Outcome OF LONG\nDIM b AS Outcome OF LONG\nDIM c AS Outcome OF INTEGER\n");
    Assert.That(model.Errors, Is.Empty);
    var a = (UdtType)model.ModuleVariables.Values.Single(v => v.Name == "a").Type;
    var b = (UdtType)model.ModuleVariables.Values.Single(v => v.Name == "b").Type;
    var c = (UdtType)model.ModuleVariables.Values.Single(v => v.Name == "c").Type;
    Assert.Multiple(() => {
      Assert.That(a.Name, Is.EqualTo(b.Name));
      Assert.That(a.Name, Is.Not.EqualTo(c.Name));
      Assert.That(a.FindField("Value")!.Type, Is.EqualTo(PbType.Long));
      Assert.That(a.FindField("ErrorCode")!.Type, Is.EqualTo(PbType.Long));
    });
  }

  [TestCase("DIM r AS Outcome OF LONG\nPRINT PROPAGATE(r)\n")]
  [TestCase("FUNCTION F() AS Outcome OF LONG\n  F.Value = PROPAGATE(1)\nEND FUNCTION\n")]
  [TestCase("FUNCTION F() AS LONG\n DIM r AS Outcome OF LONG\n F = PROPAGATE(r)\nEND FUNCTION\n")]
  public void Bind_GivenInvalidPropagation_WhenBound_ThenRejected(string source)
    => Assert.That(Bind(source).Errors.Any(e => e.Message.Contains("Outcome")), Is.True);

  [TestCase("FUNCTION F() AS Outcome OF LONG\n  F.Value = F()? + 1\nEND FUNCTION\n")]
  [TestCase("FUNCTION F() AS Outcome OF LONG\n  DIM r AS Outcome OF LONG\n  F.Value = r ?\nEND FUNCTION\n")]
  [TestCase("FUNCTION F() AS Outcome OF LONG\n  DIM r AS Outcome OF LONG\n  F.Value = (r)?\nEND FUNCTION\n")]
  public void Parse_GivenPostfixQuestionMark_WhenPb36_ThenDiagnosticNamesPropagate(string source) {
    var ex = Assert.Throws<ParserException>(() => Bind(source));
    Assert.That(ex!.Message, Does.EndWith("postfix '?' was removed in pb36: write PROPAGATE(<expression>)"));
  }

  [Test]
  public void Bind_GivenUserProcedureNamedPropagate_WhenPb35_ThenItIsAnOrdinaryCall() {
    // PROPAGATE is reserved only where Outcome propagation exists
    var model = Bind("FUNCTION Propagate(BYVAL x AS INTEGER) AS INTEGER\n  Propagate = x + 1\nEND FUNCTION\nPRINT Propagate(1)\n", Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }

  [Test]
  public void Parse_GivenOutcomeBelowPb36_WhenParsed_ThenRejected()
    => Assert.Throws<ParserException>(() => Bind("DIM r AS Outcome OF LONG\n", Dialect.Pb35));

  private const string _SOURCE = """
    DIM calls AS SHARED LONG
    FUNCTION Fetch(BYVAL n AS LONG) AS Outcome OF LONG
      SHARED calls
      calls = calls + 1
      Fetch.Value = 40
      Fetch.ErrorCode = n
    END FUNCTION
    FUNCTION Wrap(BYVAL n AS LONG) AS Outcome OF INTEGER
      DIM v AS LONG
      v = PROPAGATE(Fetch(n)) + 2
      Wrap.Value = v
      Wrap.ErrorCode = 0
    END FUNCTION
    FUNCTION SkipIt() AS Outcome OF LONG
      SkipIt.Value = IF(0, PROPAGATE(Fetch(9)), 7)
      SkipIt.ErrorCode = 0
    END FUNCTION
    DIM result AS Outcome OF INTEGER
    DIM skipped AS Outcome OF LONG
    result = Wrap(0)
    PRINT result.Value
    PRINT result.ErrorCode
    result = Wrap(17)
    PRINT result.ErrorCode
    PRINT calls
    skipped = SkipIt()
    PRINT skipped.Value
    PRINT skipped.ErrorCode
    PRINT calls
    """;

  [Test]
  public void Bind_GivenPropagationOfFunctionCall_WhenBound_ThenSucceeds() {
    var model = Bind(_SOURCE);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }

  [Test]
  public void Compile_GivenPropagationOfFunctionCall_WhenLowered_ThenSucceeds() {
    var model = Bind(_SOURCE);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    _ = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
  }

  [Test]
  public void Compile_GivenTupleStructReturn_WhenLowered_ThenSucceeds() {
    var model = Bind("""
      FUNCTION Pair() AS (LONG, LONG)
        Pair.Item1 = 7
        Pair.Item2 = 9
      END FUNCTION
      DIM result AS (LONG, LONG)
      result = Pair()
      PRINT result.Item1
      """);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    _ = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
  }

  [Test, Category("Slow"), NonParallelizable]
  public void Execute_GivenSuccessFailureAndUntakenBranch_WhenRun_ThenReturnsOrContinuesOnce() {
    var model = Bind(_SOURCE);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(exe)), Is.EqualTo(" 42\n 0\n 17\n 2\n 7\n 0\n 2\n"));
  }

  [Test]
  public void Bind_GivenOutcomeVariable_WhenPropagated_ThenSucceeds() {
    var model = Bind("""
      FUNCTION CopyValue(BYREF input AS Outcome OF LONG) AS Outcome OF LONG
        CopyValue.Value = PROPAGATE(input)
        CopyValue.ErrorCode = 0
      END FUNCTION
      """);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }

  [Test]
  public void Bind_GivenIncorrectOutcomeArity_WhenDeclared_ThenRejected()
    => Assert.That(Bind("DIM r AS Outcome OF (LONG, INTEGER)\n").Errors.Any(e => e.Message.Contains("Outcome")), Is.True);

  [Test]
  public void Bind_GivenPlainValueAssignedToOutcome_WhenBound_ThenRejected()
    => Assert.That(Bind("DIM r AS Outcome OF LONG\nr = 3\n").Errors.Any(e => e.Message.Contains("Outcome")), Is.True);

  private const string _CLEANUP_SOURCE = """
    FUNCTION Fetch() AS Outcome OF LONG
      Fetch.ErrorCode = 9
    END FUNCTION
    FUNCTION Wrap() AS Outcome OF LONG
      DEFER PRINT 1
      TRY
        Wrap.Value = PROPAGATE(Fetch())
        PRINT 99
      FINALLY
        PRINT 2
      END TRY
    END FUNCTION
    DIM result AS Outcome OF LONG
    result = Wrap()
    PRINT result.ErrorCode
    """;

  [TestCase("Outcome OF LONG")]
  [TestCase("(LONG, LONG)")]
  public void Route_GivenHiddenRecordReturnBuffer_WhenFiltered_ThenEligible(string returnType) {
    var model = Bind($"FUNCTION F() AS {returnType}\nEND FUNCTION\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var function = model.ProcedureList.Single(p => p.Name == "F");
    Assert.That(function.HasSretParam, Is.True);
    Assert.That(CodeGenerator.BackendFilterReason(function), Is.Null);
  }

  [Test]
  public void Compile_GivenPropagationInsideCleanupScopes_WhenLowered_ThenSucceeds() {
    var model = Bind(_CLEANUP_SOURCE);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    _ = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
  }

  [Test, Category("Slow"), NonParallelizable]
  public void Execute_GivenPropagationInsideNestedCleanupScopes_WhenFailed_ThenUnwindsInOrder() {
    var model = Bind(_CLEANUP_SOURCE);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(exe)), Is.EqualTo(" 2\n 1\n 9\n"));
  }
}
