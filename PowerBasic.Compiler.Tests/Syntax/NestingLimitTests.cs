using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Syntax;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

/// <summary>
/// Every pass after the parser walks expressions and statement bodies recursively. A program nested
/// deeper than those passes have stack for used to kill the compiler with a stack overflow - a
/// thousand-term sum, a few hundred parentheses, a hundred nested IFs on a 1 MiB stack. The parser
/// now refuses such a program with a diagnostic, and pbc compiles on a stack that holds anything the
/// parser lets through.
/// </summary>
[TestFixture]
public sealed class NestingLimitTests {

  private const int _EXPRESSION = Parser.MaxExpressionDepth;
  private const int _STATEMENT = Parser.MaxStatementDepth;

  /// <summary>Four expression shapes, each <paramref name="depth"/> levels deep.</summary>
  private static IEnumerable<(string Shape, Func<int, string> Build)> Shapes() {
    yield return ("left-associative sum", depth => "1" + string.Concat(Enumerable.Repeat(" + 1", depth - 1)));
    yield return ("parentheses", depth => new string('(', depth - 1) + "1" + new string(')', depth - 1));
    yield return ("nested calls", depth => string.Concat(Enumerable.Repeat("ABS(", depth - 1)) + "1" + new string(')', depth - 1));
    yield return ("unary minus", depth => new string('-', depth - 1) + "1");
  }

  private static string NestedIfs(int levels)
    => string.Concat(Enumerable.Range(0, levels).Select(i => $"IF x = {i} THEN\r\n")) + "PRINT x\r\n"
       + string.Concat(Enumerable.Repeat("END IF\r\n", levels));

  [Test]
  public void Parse_GivenExpressionsAtTheDepthLimit_ThenTheyParse() => OnCompilerStack(() => {
    foreach (var (shape, build) in Shapes())
      Assert.DoesNotThrow(() => ParseExpression(build(_EXPRESSION)), shape);
  });

  [Test]
  public void Parse_GivenExpressionsOneLevelTooDeep_ThenExpressionTooComplex() => OnCompilerStack(() => {
    foreach (var (shape, build) in Shapes()) {
      var error = Assert.Throws<ParserException>(() => ParseExpression(build(_EXPRESSION + 1)), shape);
      Assert.That(error!.Message, Does.Contain("expression too complex"), shape);
    }
  });

  [Test]
  public void Parse_GivenTwentyThousandTermSum_ThenExpressionTooComplexInsteadOfStackOverflow() {
    var error = Assert.Throws<ParserException>(
      () => ParseExpression("1" + string.Concat(Enumerable.Repeat(" + 1", 20_000))));
    Assert.That(error!.Message, Does.Contain("expression too complex"));
  }

  [Test]
  public void Parse_GivenWideButShallowExpression_ThenItParses() {
    // a balanced tree of 4096 terms is only 13 levels deep: the limit is on depth, not on size
    string Balanced(int levels) => levels == 0 ? "1" : $"({Balanced(levels - 1)} + {Balanced(levels - 1)})";
    Assert.DoesNotThrow(() => ParseExpression(Balanced(12)));
  }

  [Test]
  public void Parse_GivenStatementsAtTheNestingLimit_ThenTheyParse()
    => OnCompilerStack(() => Assert.DoesNotThrow(() => Parse(NestedIfs(_STATEMENT - 1))));

  [Test]
  public void Parse_GivenStatementsOneLevelTooDeep_ThenStatementsNestedTooDeeply() => OnCompilerStack(() => {
    var error = Assert.Throws<ParserException>(() => Parse(NestedIfs(_STATEMENT)));
    Assert.That(error!.Message, Does.Contain("nested too deeply"));
  });

  /// <summary>
  /// Parsing at the limit takes more than a 1 MiB default thread stack (the Windows default) holds. On
  /// a thread that runs short the parser must report the program, not take the process down with it.
  /// </summary>
  [Test]
  public void Parse_GivenTheLimitOnASmallStack_ThenADiagnosticInsteadOfStackOverflow() {
    var shapes = Shapes().Select(shape => (shape.Shape, Source: shape.Build(_EXPRESSION)))
      .Append(("nested IFs", NestedIfs(_STATEMENT - 1))).ToList();
    var outcomes = new List<string>();
    var thread = new Thread(() => {
      foreach (var (shape, source) in shapes)
        try {
          if (shape == "nested IFs")
            Parse(source);
          else
            ParseExpression(source);
          outcomes.Add($"{shape}: parsed");
        } catch (ParserException error) {
          outcomes.Add($"{shape}: {error.Message}");
        }
    }, 256 * 1024);
    thread.Start();
    thread.Join();
    Assert.That(outcomes, Has.Count.EqualTo(shapes.Count));
    Assert.That(outcomes, Has.Some.Contains("too complex").Or.Some.Contains("nested too deeply"));
  }

  /// <summary>
  /// Runs <paramref name="test"/> on a thread with pbc's own stack, the stack every compile runs on:
  /// a test thread's stack differs per host (1 MiB on Windows) and holds less than the limits need.
  /// </summary>
  private static void OnCompilerStack(Action test) {
    Exception? failure = null;
    var thread = new Thread(() => {
      try {
        test();
      } catch (Exception error) {
        failure = error;
      }
    }, Driver.CompilerStackBytes);
    thread.Start();
    thread.Join();
    if (failure is not null)
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
  }

  /// <summary>
  /// The other half of the guarantee: what the parser accepts, every back end compiles. Each nested
  /// level costs the binder alone more than 10 KiB of stack, so this is what overflowed before pbc
  /// ran on a stack of its own.
  /// </summary>
  [Test]
  [Category("Slow")]
  public void Compile_GivenEverythingAtTheLimit_ThenEveryPlatformCompilesItWithoutCrashing() {
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var lines = new List<string> { "x = 1" };
      lines.AddRange(Enumerable.Range(0, _STATEMENT - 1).Select(i => $"IF x = {i} THEN"));
      lines.AddRange(Shapes().Select((shape, i) => $"y{i} = " + shape.Build(_EXPRESSION)));
      lines.Add("PRINT x");
      lines.AddRange(Enumerable.Repeat("END IF", _STATEMENT - 1));
      var source = Path.Combine(directory.FullName, "LIMIT.BAS");
      File.WriteAllLines(source, lines);

      foreach (var platform in new[] { "x86-16", "x64", "6502" })
        foreach (var optimize in new[] { "--no-optimize", "--optimize" }) {
          var stdout = new StringWriter();
          var stderr = new StringWriter();
          var exit = Driver.RunOnCompilerStack(
            ["--platform", platform, optimize, "-O", Path.Combine(directory.FullName, "LIMIT.OUT"), source],
            stdout, stderr);
          Assert.That(exit, Is.EqualTo(0), $"{platform} {optimize}: {stderr}");
        }
    } finally {
      directory.Delete(recursive: true);
    }
  }

  [TestCase("%X = {0}(1{1})\r\nPRINT %X\r\n")]
  [TestCase("$IF {0}(1{1})\r\nPRINT 1\r\n$ENDIF\r\n")]
  public void Preprocess_GivenTooDeepAConstantExpression_ThenADiagnosticInsteadOfStackOverflow(string template) {
    const int depth = 100_000;
    var source = string.Format(template, new string('(', depth), new string(')', depth));
    var stderr = new StringWriter();
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var file = Path.Combine(directory.FullName, "DEEP.BAS");
      File.WriteAllText(file, source);
      var exit = Driver.RunOnCompilerStack(["-O", Path.Combine(directory.FullName, "DEEP.EXE"), file],
        new StringWriter(), stderr);
      Assert.Multiple(() => {
        Assert.That(exit, Is.EqualTo(1));
        Assert.That(stderr.ToString(), Does.Contain("error:"));
      });
    } finally {
      directory.Delete(recursive: true);
    }
  }

  [Test]
  public void Compile_GivenTooDeepAnExpression_ThenTheCliReportsItAndFails() {
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var source = Path.Combine(directory.FullName, "DEEP.BAS");
      File.WriteAllText(source, "x = 1" + string.Concat(Enumerable.Repeat(" + 1", 20_000)) + "\r\nPRINT x\r\n");
      var stderr = new StringWriter();
      var exit = Driver.RunOnCompilerStack(["-O", Path.Combine(directory.FullName, "DEEP.EXE"), source],
        new StringWriter(), stderr);
      Assert.Multiple(() => {
        Assert.That(exit, Is.EqualTo(1));
        Assert.That(stderr.ToString(), Does.Contain("expression too complex"));
      });
    } finally {
      directory.Delete(recursive: true);
    }
  }
}
