using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// <c>DIM x AS SHARED|STATIC|LOCAL type</c> (#1031): the word counts for its own variable only. The
/// expected output is what genuine PBC 3.50 prints for the same program.
/// </summary>
[TestFixture]
[Category("Unit")]
public sealed class VariableStorageTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("local", """
      P 3
      P 1
      SUB P(BYVAL n AS INTEGER)
        DIM x AS LOCAL INTEGER, s AS LOCAL STRING, a(1 TO 2) AS LOCAL INTEGER
        PRINT x; "["; s; "]"; a(2);
        x = n : s = STR$(n) : a(2) = n * 2
        IF n > 1 THEN P n - 1
        PRINT x; s; a(2)
      END SUB
      """, """
       0 [] 0  0 [] 0  0 [] 0  1  1 2
       2  2 4
       3  3 6
       0 [] 0  1  1 2
      """),
    ("static-for-one", """
      W
      W
      SUB W
        DIM a AS INTEGER, b AS STATIC INTEGER, z(1 TO 2) AS STATIC INTEGER, y(1 TO 2) AS INTEGER, s AS SHARED INTEGER
        a = a + 1 : b = b + 1 : z(1) = z(1) + 1 : y(1) = y(1) + 1 : s = s + 1
        PRINT a; b; z(1); y(1); s
      END SUB
      """, """
       1  1  1  1  1
       1  2  2  1  2
      """),
    ("shared-for-one", """
      DIM g AS SHARED INTEGER, h AS INTEGER, k AS SHARED INTEGER
      g = 1 : h = 2 : k = 3
      Q
      SUB Q
        PRINT g; h; k
      END SUB
      """, """
       1  0  3
      """),
    ("local-in-a-static-sub", """
      Q
      Q
      SUB Q STATIC
        DIM a AS LOCAL INTEGER, b AS INTEGER
        LOCAL c%
        a = a + 1 : b = b + 1 : c% = c% + 1 : d% = d% + 1
        PRINT a; b; c%; d%
      END SUB
      """, """
       1  1  1  1
       1  2  1  2
      """),
    ("static-procedures", """
      CALL Q(1)
      CALL Q(2)
      PRINT F%(1); F%(1); G(1); G(1)
      SUB Q(BYVAL n AS INTEGER) STATIC
        DIM b AS INTEGER
        b = b + n
        PRINT b
      END SUB
      FUNCTION F%(BYVAL n AS INTEGER) STATIC
        DIM b AS INTEGER
        b = b + n
        F% = b
      END FUNCTION
      FUNCTION G(BYVAL n AS INTEGER) STATIC AS INTEGER
        DIM b AS INTEGER
        b = b + n
        G = b
      END FUNCTION
      """, """
       1
       3
       1  2  1  2
      """),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in new[] { "dos-emulated", "dos-unoptimized", "pb36", "lift", "x86-32", "x64", "6502" }
       from program in _programs
       select new TestCaseData(platform, program.Name).SetName($"Run_GivenAStorageWordInADim_ThenItMatchesPbc350({platform}, {program.Name})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAStorageWordInADim_ThenItMatchesPbc350(string platform, string name) {
    var (_, source, expected) = _programs.Single(program => program.Name == name);

    var output = platform switch {
      "dos-emulated" => RunDos(source, Dialect.Pb35, optimize: true),
      "dos-unoptimized" => RunDos(source, Dialect.Pb35, optimize: false),
      "pb36" => RunDos(source, Dialect.Pb36, optimize: true),
      "lift" => RunDos(Lift(source), Dialect.Pb35, optimize: false),
      _ => FlatTargets.Run(platform, source),
    };

    Assert.That(Lines(output), Is.EqualTo(Lines(expected)));
  }

  [Test]
  public void Render_GivenStorageWords_ThenEachStaysOnItsVariable() {
    var lifted = Lift("DIM g AS SHARED INTEGER, h AS INTEGER\nQ\nSUB Q\nDIM c AS STATIC LONG, d AS LONG\nc = c + 1\nEND SUB\n");

    Assert.That(lifted, Does.Contain("DIM g AS SHARED INTEGER, h AS INTEGER").And.Contain("DIM c AS STATIC LONG, d AS LONG"));
  }

  [Test]
  public void Render_GivenADimOfASuffixedName_ThenItIsWrittenAsPbc350TakesIt() {
    var lifted = Lift("DIM m%, a%(3), x AS LONG\nm% = 1\nP\nQ\nSUB P\nDIM s$, y AS LONG\ns$ = STR$(y)\nPRINT s$\nEND SUB\n"
      + "SUB Q STATIC\nDIM c%\nc% = c% + 1\nEND SUB\n");

    Assert.That(lifted, Does.Not.Contain("m%,").And.Not.Match(@"DIM [a-z]\S*[%$]\s*(,|$)")
      .And.Contain("LOCAL s$").And.Contain("STATIC c%"));
  }

  private static string Lift(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    return PowerBasic35Emitter.Render(Binder.Bind(unit, Dialect.Pb36), unit);
  }

  private static string RunDos(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 20_000_000);
    Assert.That(fault, Is.Null, "the program faulted");
    return cpu.Output;
  }

  private static string[] Lines(string text)
    => [.. text.Replace("\r", "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];
}
