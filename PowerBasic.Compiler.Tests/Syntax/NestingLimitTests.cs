using System.Text.RegularExpressions;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using PowerBasic.Compiler.Tests.Backend;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

/// <summary>
/// Source nesting has no depth limit. The parser takes operators, parentheses, signs and call
/// arguments apart on an explicit stack of its own, so expressions of any depth parse without
/// recursing. Statements, and every pass after the parser, still recurse, but move on to a fresh stack
/// when the current one runs low (<see cref="StackGuard"/>). Either way a deep program compiles on any
/// thread, the 1 MiB default of a Windows thread included, instead of overflowing its stack.
/// </summary>
[TestFixture]
public sealed class NestingLimitTests {

  private const int _DEEP = 10_000;
  private const int _TINY_STACK = 128 * 1024;
  private const int _SMALL_STACK = 256 * 1024;
  private const int _DEFAULT_STACK = 1024 * 1024;

  /// <summary>
  /// Expression shapes, each <c>depth</c> levels deep around a leaf <c>one</c> that equals 1, and the
  /// value they compute.
  /// </summary>
  private static IEnumerable<(string Shape, Func<int, string, string> Build, Func<int, int> Value)> Shapes() {
    yield return ("left-associative sum", (depth, one) => one + string.Concat(Enumerable.Repeat(" + " + one, depth - 1)), depth => depth);
    yield return ("right-nested sum", (depth, one) => string.Concat(Enumerable.Repeat(one + " + (", depth - 1)) + one + new string(')', depth - 1), depth => depth);
    yield return ("parentheses", (depth, one) => new string('(', depth - 1) + one + new string(')', depth - 1), _ => 1);
    yield return ("nested calls", (depth, one) => string.Concat(Enumerable.Repeat("ABS(", depth - 1)) + one + new string(')', depth - 1), _ => 1);
    yield return ("unary minus", (depth, one) => new string('-', depth - 1) + one, depth => depth % 2 == 1 ? 1 : -1);
    yield return ("NOT", (depth, one) => string.Concat(Enumerable.Repeat("NOT ", depth - 1)) + $"({one} - 1)", depth => depth % 2 == 1 ? 0 : -1);
    yield return ("power chain", (depth, one) => one + string.Concat(Enumerable.Repeat(" ^ " + one, depth - 1)), _ => 1);
    yield return ("mixed", (depth, one) => string.Concat(Enumerable.Repeat("-(NOT ABS(", (depth - 1) / 3)) + $"({one} - 1)" + string.Concat(Enumerable.Repeat("))", (depth - 1) / 3)),
      depth => (depth - 1) / 3);   // NOT is bitwise: -(NOT ABS(v)) = ABS(v) + 1
  }

  private static string Nested(string open, string close, int levels, string body)
    => string.Concat(Enumerable.Repeat(open + "\r\n", levels)) + body + "\r\n" + string.Concat(Enumerable.Repeat(close + "\r\n", levels));

  /// <summary>Statement shapes, each <paramref name="levels"/> deep, around a body that counts into x.</summary>
  private static IEnumerable<(string Shape, Func<int, string> Build)> Blocks() {
    yield return ("IF", levels => Nested("IF x >= 0 THEN", "END IF", levels, "x = x + 1"));
    yield return ("FOR", levels => Nested("FOR i = 1 TO 1", "NEXT i", levels, "x = x + 1"));
    yield return ("SELECT", levels => Nested("SELECT CASE x\r\nCASE ELSE", "END SELECT", levels, "x = x + 1"));
    yield return ("DO", levels => Nested("DO", "LOOP UNTIL 1", levels, "x = x + 1"));
    yield return ("WHILE", levels => Nested("WHILE w = 0", "WEND", levels, "x = x + 1\r\nw = 1"));
    yield return ("TRY", levels => Nested("TRY", "CATCH\r\nEND TRY", levels, "x = x + 1"));
  }

  /// <summary>Runs <paramref name="test"/> on a thread with only <paramref name="stackBytes"/> of stack.</summary>
  private static void OnStack(int stackBytes, Action test) {
    Exception? failure = null;
    var thread = new Thread(() => {
      try {
        test();
      } catch (Exception error) {
        failure = error;
      }
    }, stackBytes);
    thread.Start();
    thread.Join();
    if (failure is not null)
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
  }

  [Test]
  public void Parse_GivenDeepExpressions_ThenTheyParseWithoutRecursing() => OnStack(_SMALL_STACK, () => {
    foreach (var (shape, build, _) in Shapes()) {
      var depth = AstWalker.ExpressionDepth(ParseExpression(build(_DEEP, "1")));
      // parentheses leave no node of their own behind
      Assert.That(depth, shape == "parentheses" ? Is.EqualTo(1) : Is.GreaterThanOrEqualTo(_DEEP / 3), shape);
    }
    // no fresh stack needed: the operator parser keeps its nesting on a heap stack
    Assert.That(StackGuard.HopsFromThisThread, Is.Zero);
  });

  [Test]
  public void Parse_GivenNestedOperators_ThenTheTreeKeepsTheirPrecedence() {
    var expression = ParseExpression("-(1 + (2 * -(3)))");
    Assert.That(expression, Is.InstanceOf<UnaryExpr>());
    var sum = (BinaryExpr)((UnaryExpr)expression).Operand;
    Assert.That(sum.Op, Is.EqualTo(BinaryOp.Add));
    var product = (BinaryExpr)sum.Right;
    Assert.That(product.Op, Is.EqualTo(BinaryOp.Multiply));
    Assert.That(((UnaryExpr)product.Right).Operand, Is.InstanceOf<IntegerLiteralExpr>());
  }

  [Test]
  public void Parse_GivenDeeplyNestedStatementsOnASmallStack_ThenTheyParse() => OnStack(_SMALL_STACK, () => {
    foreach (var (shape, build) in Blocks())
      Assert.DoesNotThrow(() => Parse("x = 0\r\n" + build(2_000), Dialect.Pb36), shape);
  });

  [Test]
  public void BlockPreOrder_GivenDeeplyNestedStatementsOnASmallStack_ThenItVisitsThemWithoutRecursing() {
    var unit = Parse(Nested("IF x THEN", "END IF", _DEEP, "x = 1"), Dialect.Pb36);
    OnStack(_TINY_STACK, () => {
      Assert.That(AstWalker.BlockPreOrder(unit.Statements).Count(), Is.EqualTo(_DEEP + 1));
      Assert.That(StackGuard.HopsFromThisThread, Is.Zero);
    });
  }

  /// <summary>
  /// Long equate chains fold on a 128 KiB thread: plain ones, and the leading minus PB 3.0-3.2 binds to
  /// the whole chain (<c>-1 - 1 - ... - 1</c> is <c>-(1 - 1 - ... - 1)</c>).
  /// </summary>
  [TestCase(Dialect.Pb36, "%X = 1{0}", " + 1", 5_001)]
  [TestCase(Dialect.Pb30, "%X = -1{0}", " - 1", 4_999)]
  public void Bind_GivenALongEquateChainOnASmallStack_ThenItFolds(Dialect dialect, string equate, string term, int value)
    => OnStack(_TINY_STACK, () => {
      var model = Bind(string.Format(equate, string.Concat(Enumerable.Repeat(term, 5_000))), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      Assert.That(model.Equates["X"].Integer, Is.EqualTo(value));
    });

  /// <summary>
  /// A generic TYPE makes the binder search the whole program and copy the template, methods included,
  /// by walks of its own.
  /// </summary>
  [Test]
  public void Bind_GivenAGenericTypeAndDeepNestingOnASmallStack_ThenItBinds() => OnStack(_TINY_STACK, () => {
    var deep = Nested("IF y THEN", "END IF", 2_000, "x = y" + string.Concat(Enumerable.Repeat(" + y", 5_000)));
    var model = Bind("TYPE Box OF T\r\n  item AS T\r\n  SUB Put(BYVAL y AS T)\r\n" + deep + "  END SUB\r\nEND TYPE\r\n"
      + "DIM b AS Box OF LONG\r\nb.Put(1)\r\n" + deep, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  });

  private static SemanticModel Bind(string source, Dialect dialect)
    => Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect), dialect);

  /// <summary>
  /// An array literal starts an expression of its own inside each level, so that nesting does recurse,
  /// hopping stacks.
  /// </summary>
  [Test]
  public void Parse_GivenDeeplyNestedArrayLiteralsOnASmallStack_ThenTheyParse() => OnStack(_SMALL_STACK, () => {
    var unit = Parse("x = " + new string('{', _DEEP) + "1" + new string('}', _DEEP), Dialect.Pb36);
    Assert.That(AstWalker.ExpressionDepth(((AssignStmt)unit.Statements[0]).Value), Is.GreaterThanOrEqualTo(_DEEP));
  });

  [Test]
  public void Parse_GivenMalformedDeepExpression_ThenTheErrorPointsAtTheMissingParenthesis() => OnStack(_SMALL_STACK, () => {
    var error = Assert.Throws<ParserException>(() => ParseExpression(new string('(', _DEEP) + "1" + new string(')', _DEEP - 1)));
    Assert.That(error!.Message, Does.Contain("expected ')'"));
  });

  [Test]
  public void Parse_GivenWideButShallowExpression_ThenItParses() {
    string Balanced(int levels) => levels == 0 ? "1" : $"({Balanced(levels - 1)} + {Balanced(levels - 1)})";
    Assert.That(AstWalker.ExpressionDepth(ParseExpression(Balanced(12))), Is.EqualTo(13));
  }

  [Test]
  public void Preprocess_GivenADeepConstantExpressionOnASmallStack_ThenItEvaluates() => OnStack(_SMALL_STACK, () => {
    const int depth = 100_000;
    var source = $"%X = {new string('(', depth)}7{new string(')', depth)}\r\n$IF {new string('(', depth)}%X = 7{new string(')', depth)}\r\nPRINT 1\r\n$ENDIF\r\n";
    var tokens = Preprocessor.Expand("DEEP.BAS", new OneFile(source)).ToList();
    Assert.That(tokens, Has.Some.Matches<Token>(token => token.Text.Equals("PRINT", StringComparison.OrdinalIgnoreCase)));
  });

  private sealed class OneFile(string text) : ISourceProvider {
    public bool TryReadSource(string name, string? includedFrom, out string source, out string resolvedName) {
      (source, resolvedName) = (text, name);
      return true;
    }
  }

  /// <summary>
  /// The whole compiler, every pass, back end and emitter included, on a 256 KiB thread: 200-deep
  /// expressions and 40-deep blocks, more than such a stack holds without the hops. A program too big
  /// for the 16-bit and 6502 address spaces is refused with the size diagnostic, never with a crash.
  /// </summary>
  [Test]
  [Category("Slow")]
  public void Compile_GivenDeepNestingOnASmallStack_ThenEveryPlatformAndEmitterCompilesIt() {
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var source = Path.Combine(directory.FullName, "DEEP.BAS");
      File.WriteAllText(source, DeepProgram(200, 40));
      var withoutTry = Path.Combine(directory.FullName, "NOTRY.BAS");   // the C emitter declines TRY
      File.WriteAllText(withoutTry, DeepProgram(200, 40, withTry: false));
      var modes = new[] { "x86-16", "x64", "6502" }
        .SelectMany(platform => new[] { "--no-optimize", "--optimize" }
          .Select(optimize => (Args: new[] { "--platform", platform, optimize }, Source: source)))
        .Append((["--emit-basic"], source)).Append((["--emit-c"], withoutTry));
      foreach (var (args, input) in modes)
        OnStack(_SMALL_STACK, () => {
          var stderr = new StringWriter();
          var exit = Driver.Run(["--dialect", "pb36", .. args, "-O", Path.Combine(directory.FullName, "DEEP.OUT"), input],
            TextWriter.Null, stderr);
          Assert.That(exit == 0 || Regex.IsMatch(stderr.ToString(), "bytes fit|past the top of memory"),
            $"{string.Join(' ', args)}: exit {exit}: {stderr}");
        });
    } finally {
      directory.Delete(recursive: true);
    }
  }

  /// <summary>
  /// The PowerBASIC back-emitter, and the source-level optimizations it shows (statement pruning and
  /// pure-function folding), on a 256 KiB thread: they need no code generation, so they get the deep
  /// shapes in full.
  /// </summary>
  [Test]
  [Category("Slow")]
  public void EmitBasic_GivenDeepNestingOnASmallStack_ThenItWritesTheProgram() {
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var source = Path.Combine(directory.FullName, "DEEP.BAS");
      // pure functions the folder interprets: one deep expression, and one deep block
      var pureFunctions = "FUNCTION f%(BYVAL a%)\r\nf% = " + new string('-', 3_000) + "a%\r\nEND FUNCTION\r\n"
        + "FUNCTION g%(BYVAL a%)\r\n" + Nested("IF a% > 0 THEN", "END IF", 2_000, "g% = a%") + "END FUNCTION\r\n"
        + "PRINT f%(3) + g%(3)\r\n";
      var jumps = "GOTO l1\r\nl1:\r\nGOTO l2\r\nl2:\r\n";   // a GOTO chain the pruner threads
      var assignment = $"x = {Shapes().Last().Build(3_000, "y")}\r\n";   // an assignment, not a PRINT, at the top level
      File.WriteAllText(source, pureFunctions + jumps + assignment + DeepProgram(3_000, 1_000));
      OnStack(_SMALL_STACK, () => {
        var stderr = new StringWriter();
        var exit = Driver.Run(["--dialect", "pb36", "--emit-basic", "-O", Path.Combine(directory.FullName, "DEEP.OUT"), source],
          TextWriter.Null, stderr);
        Assert.That(exit, Is.EqualTo(0), stderr.ToString());
      });
    } finally {
      directory.Delete(recursive: true);
    }
  }

  /// <summary>
  /// Statements a thousand levels deep, which the code size of some blocks allows only on x64, compile
  /// on a 128 KiB thread: the walks over nested bodies before and after the HIR use no recursion, and
  /// the passes that do recurse move on to a fresh stack.
  /// </summary>
  [TestCase("--no-optimize")]
  [TestCase("--optimize")]
  [Category("Slow")]
  public void Compile_GivenAThousandNestedStatementsOnASmallStack_ThenTheyCompile(string optimize)
    => CompileOnTinyStack("x = 0\r\n" + string.Concat(Blocks().Where(block => block.Shape is "IF" or "SELECT" or "DO")
         .Select(block => block.Build(1_000))) + "PRINT x\r\n", optimize);

  /// <summary>
  /// The same in a SUB, whose body the binder walks in passes of its own, with a DIM initializer the
  /// binder splices into it. (Not optimized: the optimizer takes superlinear time in the depth.)
  /// </summary>
  [Test]
  [Category("Slow")]
  public void Compile_GivenADeeplyNestedProcedureOnASmallStack_ThenItCompiles()
    => CompileOnTinyStack("SUB s\r\nSHARED x\r\nDIM q AS INTEGER = 1\r\n" + Nested("IF x >= 0 THEN", "END IF", 1_000, "x = x + q")
         + "END SUB\r\nx = 0\r\nCALL s\r\nPRINT x\r\n", "--no-optimize");

  private static void CompileOnTinyStack(string program, string optimize) {
    var directory = Directory.CreateTempSubdirectory("pbc-nesting-");
    try {
      var source = Path.Combine(directory.FullName, "DEEP.BAS");
      File.WriteAllText(source, program);
      OnStack(_TINY_STACK, () => {
        var stderr = new StringWriter();
        var output = Path.Combine(directory.FullName, "DEEP");
        var exit = Driver.Run(["--dialect", "pb36", "--platform", "x64", optimize, "-O", output, source], TextWriter.Null, stderr);
        Assert.That(exit, Is.EqualTo(0), stderr.ToString());
      });
    } finally {
      directory.Delete(recursive: true);
    }
  }

  /// <summary>
  /// Deep programs do not only compile on a 1 MiB thread, they compute what they say. The 6502 program
  /// is small enough for the C64's memory, and has no TRY, which keeps the optimizer out of the whole
  /// program.
  /// </summary>
  [TestCase("x64", 2_000, 150, true)]
  [TestCase("6502", 20, 4, false)]
  [Category("Slow")]
  public void Run_GivenDeepNesting_ThenTheProgramPrintsTheRightValues(string platform, int depth, int levels, bool withTry) {
    string? output = null;
    OnStack(_DEFAULT_STACK, () => output = FlatTargets.RunOn(platform, DeepProgram(depth, levels, withTry)));
    var expected = Shapes().SelectMany(shape => new[] { shape.Value(depth), shape.Value(depth) })
      .Append(Blocks().Count(block => withTry || block.Shape != "TRY"));
    Assert.That(output!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .Select(int.Parse), Is.EqualTo(expected));
  }

  /// <summary>
  /// The optimizer's own recursions on a 256 KiB thread: float trees it narrows to integers (a sum of
  /// INTEGERs is a float sum until it is stored), the integer sum that leaves, which it reads as a
  /// polynomial and tries to saturate, and a string concatenation the lowering walks.
  /// </summary>
  [Test]
  [Category("Slow")]
  public void Run_GivenDeepTreesForTheOptimizerOnASmallStack_ThenTheyCompileAndComputeTheRightValues() {
    // TIMER is never negative, so these are 1, but no constant propagation can know it
    const string Source = """
      y = 1 + (TIMER < 0)
      z% = 1 + (TIMER < 0)
      a$ = "a"
      n& = {0}y
      PRINT n&
      s% = z%{1}
      PRINT s%
      PRINT LEN(a${2})
      """;
    var program = string.Format(Source.ReplaceLineEndings("\r\n"), new string('-', 3_000),
      string.Concat(Enumerable.Repeat(" + z%", 2_999)), string.Concat(Enumerable.Repeat(" + a$", 999)));
    string? output = null;
    OnStack(_SMALL_STACK, () => output = FlatTargets.RunOn("x64", program));
    Assert.That(output!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
      Is.EqualTo(new[] { "1", "3000", "1000" }));
  }

  /// <summary>
  /// A generator whose YIELDs sit a thousand levels deep, on a 128 KiB thread: the binder flattens its
  /// body into a state machine by passes of its own, and the program still yields what it says.
  /// </summary>
  [Test]
  [Category("Slow")]
  public void Run_GivenADeeplyNestedGeneratorOnASmallStack_ThenItYieldsItsValues() {
    var program = "FUNCTION Gen() AS INTEGER\r\n" + Nested("IF TIMER >= 0 THEN", "END IF", 1_000, "YIELD 7\r\nYIELD 8")
      + "END FUNCTION\r\nFOR EACH n% IN Gen()\r\nPRINT n%\r\nNEXT\r\n";
    string? output = null;
    OnStack(_TINY_STACK, () => output = FlatTargets.RunOn("x64", program));
    Assert.That(output!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
      Is.EqualTo(new[] { "7", "8" }));
  }

  /// <summary>
  /// Every expression shape <paramref name="depth"/> deep, once around a constant and once around a
  /// variable (which no constant folding takes apart), then every block shape <paramref name="levels"/> deep.
  /// Each shape gets a basic block of its own: the x86 instruction scheduler takes quadratic time in
  /// the length of a block.
  /// </summary>
  private static string DeepProgram(int depth, int levels, bool withTry = true)
    => "y = 1\r\n" + string.Concat(Shapes().Select(shape
         => $"IF y = 1 THEN\r\nPRINT {shape.Build(depth, "1")}\r\nPRINT {shape.Build(depth, "y")}\r\nEND IF\r\n"))
       + "x = 0\r\n" + string.Concat(Blocks().Where(block => withTry || block.Shape != "TRY").Select(block => block.Build(levels)))
       + "PRINT x\r\n";
}
