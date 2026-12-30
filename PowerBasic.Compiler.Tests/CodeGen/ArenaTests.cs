using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
[NonParallelizable]
public sealed class ArenaTests {

  private static SemanticModel Bind(string source) =>
    Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "arena.bas", Dialect.Pb36), "arena.bas", Dialect.Pb36), Dialect.Pb36);

  private static string Run(string source) {
    var model = Bind(source);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var executable = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(executable));
  }

  [Test]
  public void Execute_GivenRepeatedNestedRegions_WhenExited_ThenStorageIsReusedAndZeroed() {
    const string source = """
      DIM DYNAMIC persistent(1 TO 10) AS INTEGER
      persistent(1) = 77
      DIM i AS INTEGER
      FOR i = 1 TO 20
        ARENA
          DIM ARENA a(1 TO 8000) AS INTEGER
          a(1) = 42
          ARENA
            DIM ARENA scratch(1 TO 8000) AS INTEGER
            IF scratch(1) <> 0 THEN ERROR 5
            scratch(1) = 99
          END ARENA
          IF a(1) <> 42 THEN ERROR 5
        END ARENA
      NEXT i
      PRINT persistent(1)
      """;
    Assert.That(Run(source), Is.EqualTo(" 77\n"));
  }

  [Test]
  public void Execute_GivenFaultInRegion_WhenCaught_ThenOriginalErrorAndStorageSurvive() {
    const string source = """
      DIM i AS INTEGER
      FOR i = 1 TO 10
        TRY
          ARENA
            DIM ARENA a(1 TO 10000) AS INTEGER
            a(1) = 12
            ERROR 5
          END ARENA
        CATCH
          IF ERR <> 5 THEN ERROR 6
        END TRY
      NEXT i
      PRINT "ok"
      """;
    Assert.That(Run(source), Is.EqualTo("ok\n"));
  }

  [Test]
  public void Execute_GivenRuntimeBoundsAndOrdinaryAllocationInsideRegion_WhenExited_ThenBothLifetimesAreCorrect() {
    const string source = """
      DIM n AS INTEGER
      DIM DYNAMIC keep(1 TO 1) AS INTEGER
      n = 4
      ARENA
        DIM ARENA a(-n TO n) AS INTEGER
        DIM ARENA b(1 TO n) AS INTEGER
        REDIM keep(1 TO n)
        keep(n) = 77
        a(-n) = 11
        b(n) = 22
        PRINT LBOUND(a); UBOUND(a); a(-n); b(n)
      END ARENA
      PRINT keep(n)
      """;
    Assert.That(Run(source), Is.EqualTo("-4  4  11  22\n 77\n"));
  }

  /// <summary>The live regions share 32752 bytes; a dynamic array has a block of its own and takes none of them (#954).</summary>
  [Test]
  public void Execute_GivenOverlappingHeapRequests_WhenRejected_ThenErrorSevenAndPreviousContentsSurvive() {
    const string source = """
      DIM DYNAMIC keep(1 TO 18000) AS INTEGER
      keep(1) = 42
      ARENA
        DIM ARENA outer(1 TO 16000) AS INTEGER
        outer(1) = 43
        PRINT "fits"
        TRY
          ARENA
            DIM ARENA inner(1 TO 8000) AS INTEGER
            DIM ARENA more(1 TO 16000) AS INTEGER
            PRINT "unreached"
          END ARENA
        CATCH
          PRINT ERR
        END TRY
        PRINT outer(1)
      END ARENA
      ARENA
        DIM ARENA b(1 TO 8000) AS INTEGER
        PRINT b(1); keep(1)
      END ARENA
      """;
    Assert.That(Run(source), Is.EqualTo("fits\n 7\n 43\n 0  42\n"));
  }

  [Test]
  public void Execute_GivenRecursiveProcedureRegions_WhenInnerReturns_ThenOuterDataIsIntact() {
    const string source = """
      DECLARE SUB Work(BYVAL n AS INTEGER)
      Work 1
      SUB Work(BYVAL n AS INTEGER)
        ARENA
          DIM ARENA a(1 TO 8) AS INTEGER
          a(1) = n
          IF n < 3 THEN Work n + 1
          PRINT a(1)
        END ARENA
      END SUB
      """;
    Assert.That(Run(source), Is.EqualTo(" 3\n 2\n 1\n"));
  }

  [TestCase("DIM ARENA a(1 TO 4) AS INTEGER")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nEND ARENA\nPRINT a(1)")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS STRING\nEND ARENA")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nREDIM a(8)\nEND ARENA")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nPRINT VARPTR(a(1))\nEND ARENA")]
  [TestCase("ARENA\nGOTO done\nEND ARENA\ndone: PRINT 1")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nPRINT a(1, 2)\nEND ARENA")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nEND ARENA\nPRINT LBOUND(a)")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nERASE a\nEND ARENA")]
  [TestCase("ON ERROR RESUME NEXT\nARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nEND ARENA")]
  [TestCase("DIM DYNAMIC b(1 TO 4) AS INTEGER\nARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nEND ARENA\nb() = a(1 TO 4)")]
  [TestCase("ARENA\nDIM ARENA a(1 TO 4) AS INTEGER\nEND ARENA\nFOR EACH i IN a\nPRINT i\nNEXT")]
  public void Bind_GivenInvalidLifetime_WhenBound_ThenRejected(string source) {
    Assert.That(Bind(source).Errors, Is.Not.Empty);
  }
}
