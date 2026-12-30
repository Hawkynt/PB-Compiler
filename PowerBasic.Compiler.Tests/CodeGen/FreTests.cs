using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// FRE reports pbc's own memory (#973, #954 stage 1): -1 the largest block DOS can still give an array,
/// -2 the stack left above the probe threshold, anything else the free string space after a
/// compaction. PBC 3.50 answers for its own layout - 534112, 1926 and 32750 for the probe of #954 -
/// and those are recorded here beside pbc's, not expected: a program asks FRE whether something
/// fits, and only the memory it has can answer that (docs/QUIRKS.md).
/// </summary>
[TestFixture]
public sealed class FreTests {

  /// <summary>PBC 3.50's answers to FRE(-1), FRE(-2) and FRE(0) at the start of the #954 probe: not pbc's goal.</summary>
  internal static readonly (int Arrays, int Stack, int Strings) Pbc350Probe = (534112, 1926, 32750);

  private static long[] Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    return [.. cpu.Output.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(long.Parse)];
  }

  private static IEnumerable<TestCaseData> Builds() {
    yield return new TestCaseData(Dialect.Pb35, false);
    yield return new TestCaseData(Dialect.Pb35, true);
    yield return new TestCaseData(Dialect.Pb36, true);
  }

  [TestCaseSource(nameof(Builds))]
  public void FreMinusOne_ThenItIsTheMemoryLeft_FallsByWhatAREDIMTakes_AndComesBackAfterERASE(Dialect dialect,
      bool optimize) {
    const string source = """
      $DYNAMIC
      DIM a(0) AS DWORD
      ERASE a
      PRINT FRE(-1)
      REDIM a(0 TO 15999) AS DWORD
      a(15999) = 1
      PRINT FRE(-1)
      ERASE a
      PRINT FRE(-1)
      """;
    var answers = Run(source, dialect, optimize);
    Assert.Multiple(() => {
      Assert.That(answers[0], Is.InRange(400000, 640000), "conventional memory behind the program");
      Assert.That(answers[0] - answers[1], Is.EqualTo(64016), "16000 DWORDs and the header paragraph; PBC 3.50 takes 64032");
      Assert.That(answers[2], Is.EqualTo(answers[0]), "ERASE gives the block back");
    });
  }

  [TestCaseSource(nameof(Builds))]
  public void FreMinusTwo_ThenItIsTheStackLeft_AndLessInsideADeeperProcedure(Dialect dialect, bool optimize) {
    const string source = """
      DECLARE SUB Deeper(BYVAL n%)
      PRINT FRE(-2)
      Deeper 3
      END
      SUB Deeper(BYVAL n%)
        DIM pad(1 TO 40) AS INTEGER
        pad(n%) = n%
        IF n% > 0 THEN Deeper n% - 1 ELSE PRINT FRE(-2)
      END SUB
      """;
    var answers = Run(source, dialect, optimize);
    Assert.Multiple(() => {
      Assert.That(answers[0], Is.GreaterThan(1000));
      Assert.That(answers[1], Is.LessThan(answers[0] - 4 * 4), "four frames, each at least a return address and BP");
    });
  }

  [TestCase(1024)]
  [TestCase(2048)]
  public void FreMinusTwo_GivenAStack_ThenItIsWithinIt(int stack) {
    var answers = Run($"$STACK {stack}\nPRINT FRE(-2)\n", Dialect.Pb35, optimize: false);
    Assert.That(answers[0], Is.InRange(stack - 64, stack));
  }

  [TestCaseSource(nameof(Builds))]
  public void FreZero_ThenItIsTheFreeStringSpace_LikeFreOfAString_AndAStringTakesItsLengthFromIt(Dialect dialect,
      bool optimize) {
    const string source = """
      DIM s AS STRING
      PRINT FRE(0)
      PRINT FRE("")
      PRINT FRE(-3)
      s = SPACE$(1000)
      PRINT FRE(0)
      s = ""
      PRINT FRE(0)
      PRINT LEN(s)
      """;
    var answers = Run(source, dialect, optimize);
    Assert.Multiple(() => {
      Assert.That(answers[0], Is.InRange(30000, 0xFFF0));
      Assert.That(answers[1], Is.EqualTo(answers[0]), "FRE(\"\") answers as FRE(0)");
      Assert.That(answers[2], Is.EqualTo(answers[0]), "a negative value other than -1 and -2 is the string space");
      Assert.That(answers[0] - answers[3], Is.InRange(1000, 1016), "the string and its header");
      Assert.That(answers[4], Is.EqualTo(answers[0]), "the compaction FRE runs takes the freed string back");
    });
  }

  /// <summary>
  /// Both runtime sections are emitted on demand only, so neither the untrimmed pb35 layout nor a
  /// trimmed one carries them for a program without FRE and without a dynamic array.
  /// </summary>
  [TestCaseSource(nameof(Builds))]
  public void AProgramWithoutFre_ThenItsImageHoldsNeitherFreNorTheDosBlockAllocator(Dialect dialect, bool optimize) {
    const string source = "DIM a(0 TO 99) AS LONG\na(5) = 7\nPRINT a(5); LEN(SPACE$(3))\n";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    var generator = new CodeGenerator(model) { Optimize = optimize };
    Assert.That(generator.EmitExecutable(), Is.Not.Empty);
    var labels = generator.DescribeImage().RuntimeLabels.Select(label => label.Name).ToList();

    Assert.That(labels, Does.Not.Contain("rt_fre").And.None.StartsWith("rt_dosblk"));
    Assert.That(PowerBasic.Compiler.Runtime.DosRuntime.OnDemandSections.Keys, Does.Contain("fre").And.Contain("dosblock"));
  }

  [Test]
  public void AProgramWithFre_ThenItCarriesFre_AndStillNotTheDosBlockAllocator() {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize("PRINT FRE(-1)\n", "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    var generator = new CodeGenerator(model) { Optimize = false };
    Assert.That(generator.EmitExecutable(), Is.Not.Empty);
    var labels = generator.DescribeImage().RuntimeLabels.Select(label => label.Name).ToList();

    Assert.That(labels, Does.Contain("rt_fre"));
    Assert.That(labels, Has.None.StartsWith("rt_dosblk"));
  }
}
