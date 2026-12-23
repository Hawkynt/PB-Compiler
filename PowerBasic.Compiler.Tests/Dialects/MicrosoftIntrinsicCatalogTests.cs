using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Dialects;

/// <summary>
/// The built-in function catalog is PowerBASIC's; the Microsoft lineage has a smaller one. Expected
/// files were captured from the genuine compilers and interpreters (BC 4.50, BC 7.00, QBasic 1.1,
/// BASCOM 1.00, QB 3.00, GW-BASIC 3.23), the same programs tests/diff runs against them.
/// </summary>
[TestFixture]
public sealed class MicrosoftIntrinsicCatalogTests {

  private const string _QB4_SOURCE = """
    DECLARE FUNCTION MAX% (A%, B%)
    DECLARE FUNCTION ROUND! (X!)
    DECLARE FUNCTION REPEAT$ (N%, S$)
    OPEN "RESULT.TXT" FOR OUTPUT AS #1
    PRINT #1, MAX%(3, 9); ROUND!(2.75); REPEAT$(3, "AB")
    PRINT #1, INSTR(3, "ABCABC", "B"); INSTR("ABCABC", "C")
    DIM TALLY(4)
    TALLY(2) = 7
    PRINT #1, TALLY(2); TALLY(1)
    VERIFY = 5: CEIL = 6
    PRINT #1, VERIFY + CEIL
    CLOSE #1
    END

    FUNCTION MAX% (A%, B%)
      IF A% > B% THEN MAX% = A% ELSE MAX% = B%
    END FUNCTION

    FUNCTION ROUND! (X!)
      ROUND! = INT(X! + .5) * 10
    END FUNCTION

    FUNCTION REPEAT$ (N%, S$)
      T$ = ""
      FOR I% = 1 TO N%: T$ = T$ + S$ + "-": NEXT I%
      REPEAT$ = T$
    END FUNCTION
    """;

  private const string _QB4_EXPECTED = " 9  30 AB-AB-AB-\r\n 5  3 \r\n 7  0 \r\n 11 \r\n";

  private const string _EARLY_SOURCE = """
    30 OPEN "RESULT.TXT" FOR OUTPUT AS #1
    40 DIM TALLY(3), ROUND(2)
    50 TALLY(1) = 5: ROUND(2) = 7
    60 VERIFY = 2: CEIL = 3: INSTAT = 4: MIN = 1: MAX = 9
    70 UCASE$ = "U": LTRIM$ = "L": BIN$ = "B"
    80 SEEK = 6: CLNG = 8: FREEFILE = 10
    90 PRINT #1, TALLY(1); ROUND(2); VERIFY + CEIL + INSTAT; MIN; MAX
    100 PRINT #1, UCASE$; LTRIM$; BIN$; SEEK + CLNG + FREEFILE
    110 PRINT #1, INSTR(3, "ABCABC", "B"); INSTR(5, "ABCABC", "C"); INSTR(7, "ABC", "A")
    120 CLOSE #1
    130 END
    """;

  private const string _EARLY_EXPECTED = " 5  7  9  1  9 \r\nULB 24 \r\n 5  6  0 \r\n";

  /// <summary>Binds numbered lines, which every Microsoft release reads and the interpreters require.</summary>
  private static SemanticModel BindLines(Dialect dialect, params string[] lines)
    => Bind(string.Join("\n", lines.Select((line, i) => $"{(i + 1) * 10} {line}")), dialect);

  /// <summary>Whether the front end refuses one numbered line, in the parser or in the binder.</summary>
  private static bool Refuses(Dialect dialect, string line) {
    try {
      return BindLines(dialect, line).Errors.Count > 0;
    } catch (ParserException) {
      return true;
    }
  }

  private static SemanticModel Bind(string source, Dialect dialect)
    => Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Bind(source, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    // QB 1-3 and GW close sequential output with a ^Z; the captures are compared without it
    return Cpu8086.Run(image).FileContent("RESULT.TXT").TrimEnd('\u001a');
  }

  [TestCase(Dialect.Qb40, false)]
  [TestCase(Dialect.Qb45, false)]
  [TestCase(Dialect.Qb45, true)]
  [TestCase(Dialect.Qbasic, false)]
  [TestCase(Dialect.Pds70, false)]
  [TestCase(Dialect.Pds71, true)]
  public void Call_GivenFunctionsNamedLikePowerBasicBuiltins_ThenTheProgramsOwnFunctionsRun(Dialect dialect, bool optimize)
    => Assert.That(Run(_QB4_SOURCE, dialect, optimize), Is.EqualTo(_QB4_EXPECTED));

  [TestCase(Dialect.Gw, false)]
  [TestCase(Dialect.Basica, true)]
  [TestCase(Dialect.Qb10, false)]
  [TestCase(Dialect.Qb20, true)]
  [TestCase(Dialect.Qb30, false)]
  public void Assign_GivenVariablesAndArraysNamedLikeLaterBuiltins_ThenTheyAreOrdinaryStorage(Dialect dialect, bool optimize)
    => Assert.That(Run(_EARLY_SOURCE.ReplaceLineEndings("\n"), dialect, optimize), Is.EqualTo(_EARLY_EXPECTED));

  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Qb10)]
  public void Render_GivenFunctionsNamedLikePowerBasicBuiltins_ThenThePb35RecompileKeepsThem(Dialect dialect) {
    var source = dialect == Dialect.Qb10 ? _EARLY_SOURCE : _QB4_SOURCE;
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var rendered = PowerBasic.Compiler.Emit.PowerBasic35Emitter.Render(Binder.Bind(unit, dialect), unit);
    Assert.That(Run(rendered, Dialect.Pb35, false), Is.EqualTo(dialect == Dialect.Qb10 ? _EARLY_EXPECTED : _QB4_EXPECTED));
  }

  [TestCase("X = TALLY(\"A\", \"B\")")]
  [TestCase("X$ = TRIM$(\"A\")")]
  public void Bind_GivenAPowerBasicOnlyBuiltinWithNoDefinition_ThenItIsRefused(string statement) {
    Assert.That(BindLines(Dialect.Qb45, statement).Errors, Is.Not.Empty);
    Assert.That(BindLines(Dialect.Pb35, statement).Errors, Is.Empty);
  }

  [TestCase("X = CLNG(2.5)", Dialect.Qb40, true)]
  [TestCase("X$ = UCASE$(\"a\")", Dialect.Qb30, false)]
  [TestCase("X$ = UCASE$(\"a\")", Dialect.Qb45, true)]
  [TestCase("X$ = DIR$(\"*.*\")", Dialect.Qb45, false)]
  [TestCase("X$ = DIR$(\"*.*\")", Dialect.Pds70, true)]
  [TestCase("DIM A(2): X = UBOUND(A)", Dialect.Qb10, true)]
  public void Bind_GivenABuiltinAndARelease_ThenItExistsFromTheReleaseThatIntroducedIt(
      string statement, Dialect dialect, bool exists)
    => Assert.That(BindLines(dialect, statement).Errors, exists ? Is.Empty : Is.Not.Empty);

  /// <summary>
  /// A name that is no built-in of the release, called with numeric arguments, is an array the
  /// Microsoft line creates on first use (#901) - subscripted, not called.
  /// </summary>
  [TestCase("X = ROUND(2.5)", Dialect.Qb45, "ROUND()")]
  [TestCase("X = CLNG(2.5)", Dialect.Qb30, "CLNG()")]
  [TestCase("DIM A(2): X = UBOUND(A)", Dialect.Gw, "UBOUND()")]
  public void Bind_GivenANameThatIsNoBuiltinOfTheRelease_WhenSubscriptedNumerically_ThenAnImplicitArray(
      string statement, Dialect dialect, string array) {
    var model = BindLines(dialect, statement);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.IntrinsicBindings, Is.Empty);
    Assert.That(model.ModuleVariables[array].Type, Is.InstanceOf<ArrayType>());
  }

  [TestCase("X$ = STR$(1, 2)")]
  [TestCase("X$ = LTRIM$(\"A\", \"B\")")]
  [TestCase("X$ = HEX$(1, 2)")]
  [TestCase("X = ASC(\"A\", 1)")]
  [TestCase("X$ = CHR$(65, 66)")]
  [TestCase("X = RND(1, 2)")]
  [TestCase("X = PEEK(1, 2)")]
  [TestCase("X = POS")]
  [TestCase("X = FRE")]
  public void Bind_GivenAPowerBasicOnlyArgumentForm_ThenTheMicrosoftFamilyRefusesIt(string statement) {
    Assert.That(Refuses(Dialect.Qb45, statement), Is.True);
    Assert.That(Refuses(Dialect.Gw, statement), Is.True);
    Assert.That(Refuses(Dialect.Pds71, statement), Is.True);
  }

  [TestCase(Dialect.Gw)]
  [TestCase(Dialect.Qb10)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Pds71)]
  public void Bind_GivenTheFormsEveryMicrosoftReleaseAccepts_ThenNoneIsRefused(Dialect dialect)
    => Assert.That(BindLines(dialect, "X = INSTR(1, \"A\", \"B\")", "X = INSTR(\"A\", \"B\")", "X$ = MID$(\"AB\", 1)",
      "X = RND", "X = POS(0)", "X = FRE(0)", "X = LPOS(0)").Errors, Is.Empty);
}
