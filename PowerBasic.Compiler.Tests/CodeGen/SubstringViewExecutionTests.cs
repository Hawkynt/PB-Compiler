using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Backend;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>O0297: observable byte-range behavior, independent of optimizer mode and target.</summary>
[TestFixture]
public sealed class SubstringViewExecutionTests {

  private const string _SOURCE = """
    READ s$, t$, n%, i%
    PRINT LEFT$(s$, n%); "|"; RIGHT$(s$, n%); "|"; MID$(s$, i%, n%); "|"; MID$(s$, 3)
    IF MID$(s$, i%, n%) = t$ THEN PRINT "equal"
    IF t$ <> LEFT$(s$, n%) THEN PRINT "different"
    IF LEFT$(s$, n%) < RIGHT$(s$, n%) THEN PRINT "ordered"
    IF RIGHT$(s$, n%) > LEFT$(s$, n%) THEN PRINT "reverse"
    IF LEFT$(s$, n%) > LEFT$(s$, 2) THEN PRINT "prefix"
    IF MID$(s$, 99, n%) = e$ THEN PRINT "empty"
    IF LEFT$(s$, n%) <> RIGHT$(s$, 2) THEN PRINT "length"
    PRINT "|"; MID$(s$, 0, n%); "|"; MID$(s$, 99, n%); "|"; RIGHT$(s$, -1); "|"; LEFT$(s$, 99); "|"
    PRINT "|"; LEFT$(e$, n%); "|"; MID$(s$, i%, 0); "|"
    PRINT s$; t$
    DATA "abcdef", "bcd", 3, 2
    END
    """;

  private const string _EXPECTED = "abc|def|bcd|cdef\nequal\ndifferent\nordered\nreverse\nprefix\nempty\nlength\n|abc|||abcdef|\n|||\nabcdefbcd";

  private static IEnumerable<Dialect> CompilingDialects()
    => Enum.GetValues<Dialect>().Where(dialect => dialect is not (Dialect.Basica or Dialect.Gw or Dialect.Qbasic));

  private static string RunDos(Dialect dialect, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(_SOURCE, "TEST.BAS", dialect), "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }

  [TestCaseSource(nameof(CompilingDialects))]
  public void GivenSlices_WhenPrintedAndCompared_ThenBothModesProduceIdenticalBytes(Dialect dialect) {
    var faithful = RunDos(dialect, optimize: false);
    var optimized = RunDos(dialect, optimize: true);
    Assert.That(optimized, Is.EqualTo(faithful));
    Assert.That(Vice.Normalize(optimized), Is.EqualTo(_EXPECTED));
  }

  [TestCaseSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))]
  public void GivenSlices_WhenExecutedOnEachTarget_ThenViewsMatchMaterializedStrings(string platform) {
    var faithful = FlatTargets.Run(platform, "$OPTIMIZE OFF\n" + _SOURCE);
    var optimized = FlatTargets.Run(platform, _SOURCE);
    Assert.That(optimized, Is.EqualTo(faithful));
    Assert.That(Vice.Normalize(optimized), Is.EqualTo(_EXPECTED));
  }

  [TestCaseSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))]
  public void GivenSlices_WhenPrintedToAFile_ThenBothModesPreserveTheBytesAndBase(string platform) {
    const string source = """
      READ s$, n%
      OPEN "T.TXT" FOR OUTPUT AS #1
      PRINT #1, LEFT$(s$, n%); RIGHT$(s$, n%); MID$(s$, 2, n%); MID$(s$, 99, n%)
      CLOSE #1
      OPEN "T.TXT" FOR INPUT AS #1
      LINE INPUT #1, t$
      CLOSE #1
      KILL "T.TXT"
      PRINT t$
      PRINT s$
      DATA "abcdef", 3
      END
      """;
    var faithful = FlatTargets.Run(platform, "$OPTIMIZE OFF\n" + source);
    var optimized = FlatTargets.Run(platform, source);
    Assert.That(optimized, Is.EqualTo(faithful));
    Assert.That(Vice.Normalize(optimized), Is.EqualTo("abcdefbcd\nabcdef"));
  }

}
