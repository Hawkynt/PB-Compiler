using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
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
  private const int _SMALL_STACK = 256 * 1024;

  /// <summary>Expression shapes, each <paramref name="depth"/> levels deep, and the value they compute.</summary>
  private static IEnumerable<(string Shape, Func<int, string> Build, Func<int, int> Value)> Shapes() {
    yield return ("left-associative sum", depth => "1" + string.Concat(Enumerable.Repeat(" + 1", depth - 1)), depth => depth);
    yield return ("right-nested sum", depth => string.Concat(Enumerable.Repeat("1 + (", depth - 1)) + "1" + new string(')', depth - 1), depth => depth);
    yield return ("parentheses", depth => new string('(', depth - 1) + "1" + new string(')', depth - 1), _ => 1);
    yield return ("nested calls", depth => string.Concat(Enumerable.Repeat("ABS(", depth - 1)) + "1" + new string(')', depth - 1), _ => 1);
    yield return ("unary minus", depth => new string('-', depth - 1) + "1", depth => depth % 2 == 1 ? 1 : -1);
    yield return ("NOT", depth => string.Concat(Enumerable.Repeat("NOT ", depth - 1)) + "0", depth => depth % 2 == 1 ? 0 : -1);
    yield return ("power chain", depth => "1" + string.Concat(Enumerable.Repeat(" ^ 1", depth - 1)), _ => 1);
    yield return ("mixed", depth => string.Concat(Enumerable.Repeat("-(NOT ABS(", (depth - 1) / 3)) + "0" + string.Concat(Enumerable.Repeat("))", (depth - 1) / 3)),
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
      var depth = AstWalker.ExpressionDepth(ParseExpression(build(_DEEP)));
      // parentheses leave no node of their own behind
      Assert.That(depth, shape == "parentheses" ? Is.EqualTo(1) : Is.GreaterThanOrEqualTo(_DEEP / 3), shape);
    }
    // no fresh stack needed: the operator parser keeps its nesting on a heap stack
    Assert.That(StackGuard.HopsFromThisThread, Is.Zero);
  });

  [Test]
  public void Parse_GivenDeepExpressions_ThenTheTreeIsTheRecursiveDescentOne() {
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
      Assert.DoesNotThrow(() => Parse("x = 0\r\n" + build(2_000)), shape);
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
}
