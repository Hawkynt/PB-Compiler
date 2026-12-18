using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>O0335 — observable string-key dispatch agrees with the unoptimized executable in every dialect.</summary>
[TestFixture]
public sealed class PerfectHashDifferentialTests {

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  private const string _SOURCE = """
    10 FOR I% = 1 TO 8
    20 READ K$
    30 IF K$ = "end" THEN GOTO 80
    40 IF K$ = "for" THEN GOTO 90
    50 IF K$ = "get" THEN GOTO 100
    60 IF K$ = "hex" THEN GOTO 110
    70 PRINT "miss": GOTO 120
    80 PRINT "end": GOTO 120
    90 PRINT "for": GOTO 120
    100 PRINT "get": GOTO 120
    110 PRINT "hex"
    120 NEXT I%
    130 END
    140 DATA "end","for","get","hex","else","fox","he","zzz"
    """;

  private const string _SHORT_SOURCE = """
    10 FOR I% = 1 TO 8
    20 READ K$
    30 IF K$ = "a" THEN GOTO 80
    40 IF K$ = "aa" THEN GOTO 90
    50 IF K$ = "ab" THEN GOTO 100
    60 IF K$ = "ac" THEN GOTO 110
    70 PRINT "miss": GOTO 120
    80 PRINT "a": GOTO 120
    90 PRINT "aa": GOTO 120
    100 PRINT "ab": GOTO 120
    110 PRINT "ac"
    120 NEXT I%
    130 END
    140 DATA "a","aa","ab","ac","b","ba","abc","az"
    """;

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Run_GivenStaticKeywords_ThenMembersAndCollidingMissesAgreeWithFaithfulBuild(Dialect dialect) {
    var faithful = Execute(dialect, false, _SOURCE);
    var optimized = Execute(dialect, true, _SOURCE);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.Replace("\r\n", "\n").Trim(),
        Is.EqualTo("end\nfor\nget\nhex\nmiss\nmiss\nmiss\nmiss"));
    });
  }

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Run_GivenVariableLengthKeywords_ThenShortCollidingMissesRetainOriginalBehavior(Dialect dialect) {
    var faithful = Execute(dialect, false, _SHORT_SOURCE);
    var optimized = Execute(dialect, true, _SHORT_SOURCE);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.Replace("\r\n", "\n").Trim(), Is.EqualTo("a\naa\nab\nac\nmiss\nmiss\nmiss\nmiss"));
    });
  }

  private static string Execute(Dialect dialect, bool optimize, string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var execution = Cpu8086.Run(image);
    Assert.That(execution.ExitCode, Is.Zero);
    return execution.Output;
  }
}
