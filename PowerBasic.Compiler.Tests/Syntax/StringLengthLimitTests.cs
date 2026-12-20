using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Tests.Syntax;

/// <summary>
/// A PowerBASIC string holds at most 32750 bytes (the default <c>$STRING 32</c> segment); one byte
/// more is runtime error 15. A literal or DATA item past that can never become a value, so the front
/// end rejects it at its own source position instead of letting a back end decline the length.
/// </summary>
[TestFixture]
public sealed class StringLengthLimitTests {

  private static string Literal(int length) => "\"" + new string('x', length) + "\"";

  [Test]
  public void Tokenize_GivenLiteralAtTheLimit_ThenOneStringToken() {
    var tokens = Lexer.Tokenize("a$ = " + Literal(32750), "TEST.BAS").ToArray();
    Assert.That(tokens.Single(t => t.Kind == TokenKind.StringLiteral).StringValue,
      Has.Length.EqualTo(32750));
  }

  [TestCase(32751)]
  [TestCase(65536)]
  public void Tokenize_GivenLiteralPastTheLimit_ThenDiagnosticAtTheLiteral(int length) {
    var e = Assert.Throws<LexerException>(() =>
      Lexer.Tokenize("a$ = " + Literal(length), "TEST.BAS").ToArray());
    Assert.Multiple(() => {
      Assert.That(e!.Position, Is.EqualTo(new SourcePosition("TEST.BAS", 1, 6)));
      Assert.That(e.Message, Does.Contain($"string literal is {length} characters long"));
    });
  }

  [Test]
  public void Parse_GivenUnquotedDataItemPastTheLimit_ThenDiagnosticAtTheItem() {
    var source = "DATA 1, " + new string('x', 32751) + "\n";
    var e = Assert.Throws<ParserException>(() => ParserTestHelper.Parse(source));
    Assert.Multiple(() => {
      Assert.That(e!.Position.Column, Is.EqualTo(9));
      Assert.That(e.Message, Does.Contain("DATA item is 32751 characters long"));
    });
  }

  [Test]
  public void Parse_GivenUnquotedDataItemAtTheLimit_ThenAccepted() {
    var unit = ParserTestHelper.Parse("DATA " + new string('x', 32750) + "\n");
    Assert.That(((DataStmt)unit.Statements[0]).Items.Single(), Has.Length.EqualTo(32750));
  }

  [Test]
  public void Parse_GivenInterpolatedTextPastTheLimit_ThenDiagnostic() {
    var source = "x$ = $\"" + new string('x', 32751) + "{1}\"\n";
    var e = Assert.Throws<ParserException>(() => ParserTestHelper.Parse(source, Dialect.Pb36));
    Assert.That(e!.Message, Does.Contain("interpolated string text is 32751 characters long"));
  }

  [Test]
  public void TryFold_GivenConcatenationPastTheLimit_ThenStaysARuntimeJoin() {
    var half = new StringLiteralExpr(default, new string('x', 20000));
    var join = new BinaryExpr(default, BinaryOp.Add, half, half);
    Assert.That(new ConstantFolder().TryFold(join), Is.Null);

    var small = new StringLiteralExpr(default, "ab");
    Assert.That(new ConstantFolder().TryFold(new BinaryExpr(default, BinaryOp.Add, small, small))?.Text,
      Is.EqualTo("abab"));
  }

  /// <summary>
  /// The 64 KiB literal used to reach the DOS selector, which reported its own routing limit
  /// (<c>rt_str_const takes a 32-bit value in a word register</c>) at no source position.
  /// </summary>
  [Test]
  public void Compile_GivenDos64KiBLiteral_ThenSourceDiagnosticNotABackEndDecline() {
    var dir = Path.Combine(Path.GetTempPath(), "pbc-strlimit-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try {
      var source = Path.Combine(dir, "LONG.BAS");
      File.WriteAllText(source, "a$ = " + Literal(65536) + "\r\nPRINT LEN(a$)\r\n");
      var stdout = new StringWriter();
      var stderr = new StringWriter();

      var code = Driver.Run([source, "--optimize", "-OZF", "-O", Path.Combine(dir, "LONG.EXE")], stdout, stderr);

      Assert.Multiple(() => {
        Assert.That(code, Is.Not.Zero);
        Assert.That(stderr.ToString(), Does.Contain("LONG.BAS(1,6): string literal is 65536 characters long"));
        Assert.That(stderr.ToString(), Does.Not.Contain("word register"));
      });
    } finally {
      try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }
  }
}
