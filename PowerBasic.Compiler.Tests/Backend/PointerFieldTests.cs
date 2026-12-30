using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Pointers kept in a TYPE and pointers compared (#1029). The expected output is what genuine
/// PBC 3.50 prints for the same program (its locals spelled <c>DIM x AS LOCAL type</c>).
/// </summary>
[TestFixture]
[Category("Unit")]
public sealed class PointerFieldTests {

  private const string _node = "TYPE Node\nv AS INTEGER\nnx AS Node PTR\niv AS INTEGER PTR\nEND TYPE\n";

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("issue", """
      TYPE Node
        v AS INTEGER
        nx AS Node PTR
      END TYPE
      DIM a AS Node, b AS Node, p AS Node PTR
      a.v = 1 : b.v = 2
      a.nx = VARPTR32(b) : b.nx = 0
      PRINT LEN(a); a.v; b.v; (a.nx <> 0); b.nx
      p = VARPTR32(a)
      WHILE p <> 0
        PRINT @p.v;
        p = @p.nx
      WEND
      PRINT
      """, """
       6  1  2 -1  0
       1  2
      """),
    ("comparisons", _node + """
      DIM a AS Node, b AS Node, p AS Node PTR, d AS DWORD
      a.nx = VARPTR32(b)
      p = 0
      PRINT (p = 0); (p = a.nx); (a.nx = VARPTR32(b))
      p = VARPTR32(a)
      PRINT (p = a.nx); (p <> a.nx); (p = VARPTR32(a))
      d = p
      PRINT (d = p); (d = VARPTR32(a))
      b.nx = p
      PRINT (b.nx = p); (b.nx = d)
      """, """
      -1  0 -1
       0 -1 -1
      -1 -1
      -1 -1
      """),
    ("through-an-array", _node + """
      DIM a AS Node, b AS Node, p AS Node PTR, n(1 TO 3) AS Node, i AS INTEGER
      FOR i = 1 TO 3 : n(i).v = i * 11 : NEXT
      n(1).nx = VARPTR32(n(2)) : n(2).nx = VARPTR32(n(3)) : n(3).nx = 0
      p = VARPTR32(n(1))
      WHILE p : PRINT @p.v; : p = @p.nx : WEND
      PRINT
      p = 0
      PRINT (p = 0); (p = a.nx)
      a.nx = p
      PRINT a.nx
      p = VARPTR32(n(1))
      IF p THEN PRINT "set"
      IF NOT a.nx THEN PRINT "null"
      """, """
       11  22  33
      -1 -1
       0
      set
      null
      """),
    ("through-the-field", _node + """
      DIM a AS Node, b AS Node, p AS Node PTR, x AS INTEGER
      x = 9 : a.iv = VARPTR32(x)
      PRINT a.@iv
      a.@iv = 5
      PRINT x
      a.nx = VARPTR32(b) : b.v = 4
      p = VARPTR32(a)
      PRINT @p.@nx.v; a.@nx.v
      """, """
       9
       5
       4  4
      """),
    ("in-a-procedure", _node + """
      Begin 3
      SUB Begin(BYVAL depth AS INTEGER)
        Grow depth, 0
      END SUB
      SUB Grow(BYVAL depth AS INTEGER, BYVAL before AS DWORD)
        LOCAL here AS Node, p AS Node PTR, x AS INTEGER
        here.v = depth
        x = depth * 2
        here.iv = VARPTR32(x)
        here.@iv = here.@iv + 1
        p = VARPTR32(here)
        PRINT @p.v; x; (@p.nx = 0); (p <> 0); (before = 0)
        IF depth > 1 THEN Grow depth - 1, VARPTR32(here)
        PRINT @p.v;
      END SUB
      """, """
       3  7 -1 -1 -1
       2  5 -1 -1  0
       1  3 -1 -1  0
       1  2  3
      """),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in new[] { "dos-emulated", "dos-unoptimized", "pb36", "lift", "x86-32", "x64", "6502" }
       from program in _programs
       select new TestCaseData(platform, program.Name).SetName($"Run_GivenAPointerInAType_ThenItMatchesPbc350({platform}, {program.Name})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAPointerInAType_ThenItMatchesPbc350(string platform, string name) {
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

  [TestCase("TYPE A\npb AS B PTR\nEND TYPE\nTYPE B\nv AS INTEGER\nEND TYPE\n", "unknown pointer target type")]
  [TestCase("TYPE A\npa AS A PTR\ninner AS A\nEND TYPE\n", "contains itself by value")]
  [TestCase("TYPE A\ninner AS A\nEND TYPE\n", "unknown type in field")]
  public void Bind_GivenATypeThatIsNotCompleteYet_ThenOnlyAPointerToItselfIsAccepted(string source, string message) {
    foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36 }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors.Select(e => e.Message), Has.Some.Contains(message), dialect.ToString());
    }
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
